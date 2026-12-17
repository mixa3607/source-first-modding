using System.Globalization;
using System.Text;
using System.Text.Json;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.PE.DotNet.Cil;
using JetBrains.Annotations;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mono;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record MonoIlReport(string Text);

public interface IMonoIlDisassembler
{
    MonoIlReport Inspect(
        string managedDir,
        string assembly,
        string fullType,
        IReadOnlyList<string> targets,
        bool raw,
        int instructionOffset,
        int instructionLimit);
}

public sealed class MonoIlDisassembler(IReferenceModuleLoader moduleLoader) : IMonoIlDisassembler
{
    private readonly IReferenceModuleLoader _moduleLoader = moduleLoader;

    public MonoIlReport Inspect(
        string managedDir,
        string assembly,
        string fullType,
        IReadOnlyList<string> targets,
        bool raw,
        int instructionOffset,
        int instructionLimit)
    {
        var dllPath = Path.Combine(managedDir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Missing Mono assembly '{assembly}.dll' under '{managedDir}'.", dllPath);

        var module = _moduleLoader.Load(dllPath);
        var metadataName = TypeNameHelper.ToMetadataName(fullType);
        var targetType = _moduleLoader.FindType(module, metadataName)
            ?? throw new InvalidDataException($"Type '{fullType}' not found in '{dllPath}'.");

        var targetMethods = CollectAllMethods(targetType);
        var limit = targets.Count > 1 ? 2 : 4;
        var seenTokens = new HashSet<uint>();
        var sections = new List<string>();

        foreach (var rawQuery in targets)
        {
            var query = rawQuery.Trim();
            if (string.IsNullOrEmpty(query))
                continue;

            var matches = ResolveMatches(module, targetType, targetMethods, query);
            if (matches.Count == 0)
            {
                sections.Add($"No CIL method matched '{query}'.");
                continue;
            }

            foreach (var method in matches.Take(limit))
            {
                var token = method.MetadataToken.ToUInt32();
                var label = $"{ReferenceModuleLoader.FormatDotFullName(method.DeclaringType)} :: {MonoDeclarationFormatter.FormatMethodDeclaration(method)}";
                if (!seenTokens.Add(token))
                {
                    sections.Add($"### {label}: already shown (token 0x{token:X8})");
                    continue;
                }

                sections.Add(FormatMethodIl(method, label, raw, instructionOffset, instructionLimit));
            }

            if (matches.Count > limit)
            {
                var extra = string.Join(", ", matches.Skip(limit).Take(12).Select(m =>
                    $"0x{m.MetadataToken.ToUInt32():X8} {ReferenceModuleLoader.FormatDotFullName(m.DeclaringType)}.{m.Name}"));
                sections.Add($"More matches (select a metadata token 0x06...): {extra}");
            }
        }

        return new MonoIlReport(string.Join("\n\n", sections));
    }

    private static List<MethodDefinition> CollectAllMethods(TypeDefinition root)
    {
        var list = new List<MethodDefinition>();
        void Walk(TypeDefinition t)
        {
            foreach (var m in t.Methods)
            {
                if (!MonoProxyResolver.IsPrivateScope(m))
                    list.Add(m);
            }

            foreach (var nt in t.NestedTypes)
                Walk(nt);
        }

        Walk(root);
        return list;
    }

    private static List<MethodDefinition> ResolveMatches(
        ModuleDefinition module,
        TypeDefinition targetType,
        List<MethodDefinition> targetMethods,
        string query)
    {
        // 1. Metadata token lookup (e.g. 0x06000123)
        if (query.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(query[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var tokenVal))
        {
            foreach (var t in module.GetAllTypes())
            {
                foreach (var m in t.Methods)
                {
                    if (m.MetadataToken.ToUInt32() == tokenVal)
                        return [m];
                }
            }

            return [];
        }

        // 2. Target type (and nested types) method match
        var qLower = query.ToLowerInvariant();
        var exact = new List<MethodDefinition>();
        var partial = new List<MethodDefinition>();
        foreach (var m in targetMethods)
        {
            var mName = m.Name?.Value ?? "";
            var declFull = ReferenceModuleLoader.FormatDotFullName(m.DeclaringType);
            var shortType = declFull.Contains('.') ? declFull[(declFull.LastIndexOf('.') + 1)..] : declFull;
            var decl = MonoDeclarationFormatter.FormatMethodDeclaration(m);

            if (string.Equals(mName, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals($"{shortType}.{mName}", query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals($"{declFull}.{mName}", query, StringComparison.OrdinalIgnoreCase))
            {
                exact.Add(m);
            }
            else if ($"{declFull}.{decl}".ToLowerInvariant().Contains(qLower, StringComparison.Ordinal))
            {
                partial.Add(m);
            }
        }

        if (exact.Count > 0 || partial.Count > 0)
            return [.. exact, .. partial];

        // 3. Cross-class lookup in the same assembly (e.g. OtherType.MethodName or OtherType..ctor)
        string? typeQuery = null;
        string? methodQuery = null;
        if (query.EndsWith("..ctor", StringComparison.OrdinalIgnoreCase))
        {
            typeQuery = query[..^"..ctor".Length];
            methodQuery = ".ctor";
        }
        else if (query.EndsWith("..cctor", StringComparison.OrdinalIgnoreCase))
        {
            typeQuery = query[..^"..cctor".Length];
            methodQuery = ".cctor";
        }
        else
        {
            var dot = query.LastIndexOf('.');
            if (dot > 0 && dot < query.Length - 1)
            {
                typeQuery = query[..dot];
                methodQuery = query[(dot + 1)..];
            }
        }

        if (!string.IsNullOrEmpty(typeQuery) && !string.IsNullOrEmpty(methodQuery))
        {
            var crossMatches = new List<MethodDefinition>();
            foreach (var t in module.GetAllTypes())
            {
                var full = ReferenceModuleLoader.FormatDotFullName(t);
                var shortName = full.Contains('.') ? full[(full.LastIndexOf('.') + 1)..] : full;
                if (!string.Equals(full, typeQuery, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(shortName, typeQuery, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var m in t.Methods)
                {
                    if (MonoProxyResolver.IsPrivateScope(m))
                        continue;
                    if (string.Equals(m.Name?.Value, methodQuery, StringComparison.OrdinalIgnoreCase))
                        crossMatches.Add(m);
                }
            }

            if (crossMatches.Count > 0)
                return crossMatches;
        }

        // 4. Fallback: search PrivateScope methods on targetType if explicitly queried by token/name
        foreach (var m in targetType.Methods)
        {
            if (string.Equals(m.Name?.Value, query, StringComparison.Ordinal))
                return [m];
        }

        return [];
    }

    private static string FormatMethodIl(
        MethodDefinition method,
        string label,
        bool raw,
        int instructionOffset,
        int instructionLimit)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### {label} @ 0x{method.MetadataToken.ToUInt32():X8}");

        if (method.CilMethodBody is not { } body)
        {
            sb.AppendLine("(no CIL body — abstract, extern, or runtime-implemented)");
            return sb.ToString().TrimEnd();
        }

        if (body.LocalVariables.Count > 0)
        {
            var locals = body.LocalVariables.Select(v =>
                $"[{v.Index}] {MonoDeclarationFormatter.FormatTypeSignature(v.VariableType)}");
            sb.AppendLine($"// Locals: {string.Join(", ", locals)}");
        }

        if (body.ExceptionHandlers.Count > 0)
        {
            foreach (var eh in body.ExceptionHandlers)
            {
                var tryStart = eh.TryStart?.Offset ?? 0;
                var tryEnd = eh.TryEnd?.Offset ?? 0;
                var handlerStart = eh.HandlerStart?.Offset ?? 0;
                var handlerEnd = eh.HandlerEnd?.Offset ?? 0;
                var excType = eh.ExceptionType is not null
                    ? $" ({ReferenceModuleLoader.FormatDotFullName(eh.ExceptionType)})"
                    : "";
                sb.AppendLine(
                    $"// EH {eh.HandlerType}{excType}: try IL_{tryStart:X4}..IL_{tryEnd:X4}, handler IL_{handlerStart:X4}..IL_{handlerEnd:X4}");
            }
        }

        var instrs = body.Instructions;
        if (instructionOffset >= instrs.Count)
        {
            sb.AppendLine($"No instructions at offset {instructionOffset} (method has {instrs.Count} instructions).");
            return sb.ToString().TrimEnd();
        }

        var end = Math.Min(instrs.Count, instructionOffset + Math.Max(1, instructionLimit));
        sb.AppendLine("```il");
        for (var i = instructionOffset; i < end; i++)
        {
            var ins = instrs[i];
            var line = FormatInstruction(ins, raw);
            sb.AppendLine(line);
        }

        sb.Append("```");
        if (end < instrs.Count)
            sb.AppendLine($"\nMore instructions: set instructionOffset to {end} (total {instrs.Count}).");

        return sb.ToString().TrimEnd();
    }

    private static string FormatInstruction(CilInstruction ins, bool raw)
    {
        var op = ins.OpCode.Mnemonic;
        var operand = FormatOperand(ins, raw, out var annotation);
        var core = string.IsNullOrEmpty(operand)
            ? $"IL_{ins.Offset:X4}: {op}"
            : $"IL_{ins.Offset:X4}: {op,-12} {operand}";
        return string.IsNullOrEmpty(annotation) ? core : $"{core}  // {annotation}";
    }

    private static string FormatOperand(CilInstruction ins, bool raw, out string? annotation)
    {
        annotation = null;
        return ins.Operand switch
        {
            null => "",
            string s => JsonSerializer.Serialize(s),
            ICilLabel lbl => $"IL_{lbl.Offset:X4}",
            IList<ICilLabel> labels => $"({string.Join(", ", labels.Select(l => $"IL_{l.Offset:X4}"))})",
            CilLocalVariable local => $"V_{local.Index}",
            AsmResolver.DotNet.Collections.Parameter param =>
                string.IsNullOrEmpty(param.Name) ? $"arg{param.Index}" : param.Name,
            IMethodDescriptor md => FormatMethodOperand(md, raw, out annotation),
            IFieldDescriptor fd => $"{ReferenceModuleLoader.FormatDotFullName(fd.DeclaringType)}::{SanitizeName(fd.Name?.Value)}",
            ITypeDescriptor td => ReferenceModuleLoader.FormatDotFullName(td),
            float f => $"{f:G9}f",
            double d => $"{d:G17}",
            _ => ins.Operand.ToString() ?? "",
        };
    }

    private static string FormatMethodOperand(IMethodDescriptor md, bool raw, out string? annotation)
    {
        annotation = null;
        var rawText = $"{ReferenceModuleLoader.FormatDotFullName(md.DeclaringType)}::{SanitizeName(md.Name?.Value)}";
        if (!raw && MonoProxyResolver.TryUnwrapProxy(md, out var targetMethod, out var targetField, out var fieldIsWrite))
        {
            if (targetField is not null)
            {
                var action = fieldIsWrite ? "stfld" : "ldfld";
                annotation = $"proxy -> {action} {ReferenceModuleLoader.FormatDotFullName(targetField.DeclaringType)}::{targetField.Name}";
                return $"<proxy 0x{md.MetadataToken.ToUInt32():X8}>";
            }

            if (targetMethod is not null)
            {
                annotation = $"proxy -> {ReferenceModuleLoader.FormatDotFullName(targetMethod.DeclaringType)}::{targetMethod.Name}";
                return $"<proxy 0x{md.MetadataToken.ToUInt32():X8}>";
            }
        }

        return rawText;
    }

    private static string SanitizeName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return "";
        if (!TypeNameHelper.HasInvisibleFormatChars(name))
            return name;

        var sb = new StringBuilder();
        foreach (var ch in name)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format)
                sb.Append($"\\u{(int)ch:x4}");
            else
                sb.Append(ch);
        }

        return sb.ToString();
    }
}
