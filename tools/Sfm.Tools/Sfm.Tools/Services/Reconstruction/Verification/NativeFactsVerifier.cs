using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class NativeFactsVerifier(SemanticFactVerifier semanticVerifier)
{
    private const int MaxExtraFactAddresses = 128;

    private readonly SemanticFactVerifier _semanticVerifier = semanticVerifier;

    public (List<string> Mismatches, List<string> Warnings, List<long> RequestedExtraFactVas) Verify(
        Il2CppIndex index,
        string fullType,
        IReadOnlyList<NativeMethodFacts> methods,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        HashSet<long> targetAddresses,
        IReadOnlyList<NativeMethodFacts>? extraCalleeFacts = null,
        string assembly = "Assembly-CSharp",
        IReadOnlyDictionary<string, HashSet<string>>? icfAliases = null,
        IReadOnlySet<string>? userAssemblies = null)
    {
        var mismatches = new List<string>();
        var warnings = new List<string>();
        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var targetSymbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));

        // Collect all invoked methods / accessed properties / events across the candidate class
        // (class-wide transitive check naturally handles inlined methods such as Update -> OnClickDecide -> Close).
        var strippedFullType = TypeNameHelper.StripGenericArgs(fullType);
        var shadowedFullName = CandidateCompiler.GetShadowedFullName(fullType);
        var referencedCallees = new HashSet<string>(StringComparer.Ordinal);
        var stringLiterals = new HashSet<string>(StringComparer.Ordinal);
        var calledExternalMethods = new HashSet<(string FullType, string MethodName, int ParamCount)>();

        CandidateCalleeCollector.Collect(
            root,
            model,
            shadowedFullName,
            strippedFullType,
            referencedCallees,
            stringLiterals,
            walkAllOverridesAndInterfaces: false,
            calledExternalMethods);

        var inlinedCallees = new HashSet<string>(StringComparer.Ordinal);
        var inlinedStrings = new HashSet<string>(StringComparer.Ordinal);
        if (extraCalleeFacts is not null)
        {
            foreach (var extra in extraCalleeFacts)
            {
                foreach (var rawCallee in extra.Callees)
                {
                    if (CalleeNormalizer.TryNormalizeNative(rawCallee) is { } norm)
                    {
                        inlinedCallees.Add(norm.FullKey);
                        inlinedCallees.Add(norm.ShortKey);
                    }
                }

                foreach (var str in extra.Strings)
                {
                    if (!string.IsNullOrEmpty(str))
                        inlinedStrings.Add(str);
                }
            }
        }

        var checkedCallees = new HashSet<string>(StringComparer.Ordinal);
        var checkedStrings = new HashSet<string>(StringComparer.Ordinal);

        foreach (var method in methods)
        {
            var hasInlinedBclThrow = method.Callees.Any(c =>
                c.StartsWith("System.IO.File$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ArgumentException$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ArgumentNullException$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ArgumentOutOfRangeException$$", StringComparison.Ordinal) ||
                c.StartsWith("System.Linq.Error$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ThrowHelper$$", StringComparison.Ordinal) ||
                c.StartsWith("System.Threading.Monitor$$", StringComparison.Ordinal));

            foreach (var rawCallee in method.Callees)
            {
                if (CalleeNormalizer.TryNormalizeNative(rawCallee) is not { } normalized)
                    continue;
                if (!checkedCallees.Add(normalized.FullKey))
                    continue;

                if (!referencedCallees.Contains(normalized.FullKey) &&
                    !referencedCallees.Contains(normalized.ShortKey) &&
                    !inlinedCallees.Contains(normalized.FullKey) &&
                    !inlinedCallees.Contains(normalized.ShortKey) &&
                    !IsInlinedNonCallableExternalOrPrivate(index, compilation, targetSymbol, strippedFullType,
                        normalized.TypePart, normalized.MethodPart, assembly) &&
                    !IsComdatSatisfied(index, normalized.TypePart, normalized.MethodPart, referencedCallees,
                        inlinedCallees, icfAliases))
                {
                    mismatches.Add($"Missing native call '{normalized.FullKey}' (observed in {method.Name}).");
                }
            }

            foreach (var str in method.Strings)
            {
                if (string.IsNullOrEmpty(str) || !checkedStrings.Add(str))
                    continue;
                if (hasInlinedBclThrow && IsBclInlinedString(str))
                    continue;

                if (!stringLiterals.Contains(str) && !inlinedStrings.Contains(str))
                {
                    mismatches.Add(
                        $"Missing native string literal {JsonSerializer.Serialize(str)} (observed in {method.Name}).");
                }
            }
        }

        _semanticVerifier.Verify(
            index,
            fullType,
            targetSymbol,
            methods,
            compilation,
            syntaxTree,
            extraCalleeFacts,
            calledExternalMethods,
            mismatches,
            warnings,
            assembly,
            userAssemblies);

        var requestedExtraVas = extraCalleeFacts is null && mismatches.Count > 0
            ? ResolveCandidateCalledVas(index, calledExternalMethods, targetAddresses)
            : [];
        return (mismatches, warnings, requestedExtraVas);
    }

    private static bool IsBclInlinedString(string s) =>
        s is "path" or "bytes" or "Empty path name is not legal." or "Path cannot be null."
            or "enumType" or "source" or "predicate" or "selector" or "collection" or "match" or "comparison"
            or "Name cannot be null" or "obj" or "start" or "name" or "value" or "index" or "count";

    private static bool IsInlinedNonCallableExternalOrPrivate(
        Il2CppIndex index,
        CSharpCompilation compilation,
        INamedTypeSymbol? targetSymbol,
        string targetFullType,
        string typePart,
        string methodPart,
        string assembly)
    {
        var assemblyImage = $"{assembly}.dll";
        if (string.Equals(typePart, targetFullType, StringComparison.Ordinal) ||
            typePart.StartsWith(targetFullType + ".", StringComparison.Ordinal))
        {
            return false;
        }

        if (RoslynSymbolHelper.IsInaccessibleExternalCall(
                compilation, targetSymbol, targetFullType, typePart, methodPart, assembly,
                CandidateCompiler.CandidateAssemblyName, out var resolvedSymbols))
        {
            return true;
        }

        var typeRows = index.ResolveTypes(typePart);
        if (resolvedSymbols.Count == 0 && typeRows.Any(r =>
                !string.Equals(r.Image, assemblyImage, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Different class in target assembly: if every overload in il2cpp.sqlite is private, C# cannot call it directly.
        var sawAny = false;
        foreach (var row in typeRows)
        {
            if (!string.Equals(row.Image, assemblyImage, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var (decl, _, _) in index.GetDumpMethodsByName(row.Id, methodPart))
            {
                sawAny = true;
                if (!decl.TrimStart().StartsWith("private ", StringComparison.Ordinal))
                    return false;
            }
        }

        return sawAny;
    }

    private static bool IsComdatSatisfied(
        Il2CppIndex index,
        string typePart,
        string methodPart,
        HashSet<string> referencedCallees,
        HashSet<string> inlinedCallees,
        IReadOnlyDictionary<string, HashSet<string>>? icfAliases)
    {
        if (icfAliases is not null
            && icfAliases.TryGetValue($"{typePart}.{methodPart}", out var configuredAliases)
            && configuredAliases.Any(alias => referencedCallees.Contains(alias) || inlinedCallees.Contains(alias)))
        {
            return true;
        }

        var typeRows = index.ResolveTypes(typePart);
        if (typeRows.Count == 0)
            return false;

        var vaHexes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in typeRows)
        {
            foreach (var (_, _, vaHex) in index.GetDumpMethodsByName(row.Id, methodPart))
            {
                if (vaHex is not null)
                    vaHexes.Add(vaHex);
            }
        }

        foreach (var vaHex in vaHexes)
        {
            foreach (var alias in index.GetComdatAliasesByVaHex(vaHex))
            {
                var parsed = Il2CppIndex.ParseDumpMethodDeclaration(alias.Declaration);
                if (parsed is null) continue;
                var aliasMethod = parsed.Value.Name;

                if (alias.Namespace.StartsWith("System.", StringComparison.Ordinal) ||
                    alias.Namespace.StartsWith("Mono.", StringComparison.Ordinal))
                {
                    return true;
                }

                var strippedAliasType = TypeNameHelper.StripGenericArgs(alias.TypeName);
                var fullAliasType = string.IsNullOrEmpty(alias.Namespace)
                    ? strippedAliasType
                    : $"{alias.Namespace}.{strippedAliasType}";
                var fullKey = $"{fullAliasType}.{aliasMethod}";
                var shortKey = $"{strippedAliasType}.{aliasMethod}";
                if (referencedCallees.Contains(fullKey) ||
                    referencedCallees.Contains(shortKey) ||
                    inlinedCallees.Contains(fullKey) ||
                    inlinedCallees.Contains(shortKey))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<long> ResolveCandidateCalledVas(
        Il2CppIndex index,
        HashSet<(string FullType, string MethodName, int ParamCount)> calledMethods,
        HashSet<long> excludeAddresses)
    {
        var vas = new List<long>();
        var seen = new HashSet<long>(excludeAddresses);

        foreach (var (calledType, methodName, _) in calledMethods)
        {
            if (vas.Count >= MaxExtraFactAddresses)
                break;

            foreach (var v in index.ResolveMethodVas(calledType, methodName))
            {
                if (seen.Add(v))
                {
                    vas.Add(v);
                    if (vas.Count >= MaxExtraFactAddresses)
                        return vas;
                }
            }
        }

        return vas;
    }
}
