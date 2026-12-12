using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static partial class ContractVerifier
{
    public static (Dictionary<string, long> MethodSizes, HashSet<string> PureNoopMethods, HashSet<long> NativeAddresses)
        LoadMethodMetadata(
            string gameAssemblyPath,
            Il2CppIndex index,
            string fullType,
            string assembly = "Assembly-CSharp")
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var allNoopCandidates = new Dictionary<string, bool>(StringComparer.Ordinal);
        var nativeAddresses = new HashSet<long>();

        var typeId = index.FindRequiredTypeId(fullType, assembly);

        using var gaStream = File.OpenRead(gameAssemblyPath);
        using var pe = new PEReader(gaStream);
        var peSections = pe.PEHeaders.SectionHeaders;

        foreach (var dm in index.GetDumpMethods(typeId, includeRanges: true))
        {
            if (dm.Va is { } va)
                nativeAddresses.Add(va);

            var parsed = Il2CppIndex.ParseDumpMethodDeclaration(dm.Declaration);
            if (parsed is null) continue;
            var key = $"{parsed.Value.Name}/{parsed.Value.ParamCount}";

            if (dm.RangeStartRva is { } startRva && dm.RangeEndRva is { } endRva)
            {
                var size = endRva - startRva;
                sizes[key] = sizes.TryGetValue(key, out var prev) ? Math.Min(prev, size) : size;
            }

            if (dm.Rva is { } rva && parsed.Value.Name is not (".ctor" or ".cctor"))
            {
                var isNoop = IsImmediateRetAtRva(gaStream, peSections, rva);
                allNoopCandidates[key] = allNoopCandidates.TryGetValue(key, out var prevNoop)
                    ? (prevNoop && isNoop)
                    : isNoop;
            }
            else
            {
                allNoopCandidates[key] = false;
            }
        }

        foreach (var nested in index.GetNestedTypes(typeId))
        {
            foreach (var va in index.GetDistinctMethodVas(nested.Id))
                nativeAddresses.Add(va);
        }

        if (nativeAddresses.Count == 0)
        {
            foreach (var (va, _) in index.GetOpenGenericScriptMethods(fullType))
                nativeAddresses.Add(va);
        }

        var pureNoops = allNoopCandidates.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        return (sizes, pureNoops, nativeAddresses);
    }

    public static List<string> Verify(string repoRoot, Il2CppIndex index, string fullType, CSharpCompilation compilation,
        SyntaxTree syntaxTree, string assembly = "Assembly-CSharp")
    {
        var mismatches = new List<string>();
        var symbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));
        if (symbol is null)
        {
            mismatches.Add($"Type '{fullType}' not found in candidate compilation (check namespace and class name).");
            return mismatches;
        }

        var typeId = index.FindRequiredTypeId(fullType, assembly);

        var candidateFieldsByName = symbol.GetMembers()
            .OfType<IFieldSymbol>()
            .GroupBy(f => f.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var candidatePropsByName = symbol.GetMembers()
            .OfType<IPropertySymbol>()
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var candidateEventsByName = symbol.GetMembers()
            .OfType<IEventSymbol>()
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var fields = index.GetFields(typeId);

        // Only read dump.cs lazily when a backing field actually has a dump_line to inspect
        string[]? dumpLines = null;
        string[] GetDumpLines()
        {
            if (dumpLines is not null)
                return dumpLines;
            var dbDir = Path.GetDirectoryName(index.DatabasePath) ?? Path.Combine(repoRoot, "extracted", "il2cpp-metadata", "output");
            var dumpPath = Path.Combine(dbDir, "dump.cs");
            dumpLines = File.Exists(dumpPath) ? File.ReadAllLines(dumpPath) : [];
            return dumpLines;
        }

        var serializedBackingProps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var fname = field.Name;
            var backingMatch = BackingFieldRegex().Match(fname);
            if (backingMatch.Success)
            {
                var propName = backingMatch.Groups[1].Value;
                if (field.DumpLine > 1 && HasSerializeFieldInDump(GetDumpLines(), field.DumpLine))
                    serializedBackingProps.Add(propName);
                if (!candidatePropsByName.ContainsKey(propName) && !candidateFieldsByName.ContainsKey(fname))
                    mismatches.Add($"Missing property '{propName}' (backing field '{fname}').");
            }
            else if (!fname.StartsWith("<", StringComparison.Ordinal) &&
                     !fname.StartsWith("$", StringComparison.Ordinal) &&
                     !fname.StartsWith("CS$<>", StringComparison.Ordinal))
            {
                if (!candidateFieldsByName.ContainsKey(fname) && !candidateEventsByName.ContainsKey(fname))
                    mismatches.Add($"Missing field '{fname}' ({field.Declaration}).");
            }
        }

        // Verify all non-compiler-generated custom attributes (plus [Serializable] / [NonSerialized])
        // against the reference Cpp2IL assembly metadata, including auto-property [field: ...] attributes.
        AttributeContractVerifier.Verify(repoRoot, assembly, fullType, symbol, mismatches);

        // Detect private-setter auto-properties that are read inside Candidate.cs without ever being assigned
        VerifyPrivateSetterAssignments(symbol, compilation, syntaxTree, serializedBackingProps, mismatches);

        var candidateMethods = new HashSet<(string Name, int ParamCount)>();
        foreach (var m in symbol.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.MethodKind is not (
                MethodKind.Ordinary
                or MethodKind.Constructor
                or MethodKind.DelegateInvoke
                or MethodKind.PropertyGet
                or MethodKind.PropertySet
                or MethodKind.EventAdd
                or MethodKind.EventRemove
                or MethodKind.UserDefinedOperator
                or MethodKind.Conversion
                or MethodKind.Destructor
                or MethodKind.ExplicitInterfaceImplementation))
            {
                continue;
            }

            candidateMethods.Add((m.Name, m.Parameters.Length));
            if (m.MethodKind == MethodKind.ExplicitInterfaceImplementation)
            {
                var dot = m.Name.LastIndexOf('.');
                if (dot >= 0)
                    candidateMethods.Add((m.Name[(dot + 1)..], m.Parameters.Length));
            }
        }

        foreach (var dm in index.GetDumpMethods(typeId))
        {
            var parsed = Il2CppIndex.ParseDumpMethodDeclaration(dm.Declaration);
            if (parsed is null) continue;
            var mName = parsed.Value.Name;
            var paramCount = parsed.Value.ParamCount;
            var lastDot = mName.LastIndexOf('.');
            var memberName = lastDot >= 0 ? mName[(lastDot + 1)..] : mName;
            if (mName == ".cctor" || memberName.Contains('<') || memberName.Contains('>'))
                continue;
            if (!candidateMethods.Contains((mName, paramCount)) &&
                !(lastDot > 0 && candidateMethods.Contains((memberName, paramCount))))
            {
                mismatches.Add($"Missing method '{mName}' with {paramCount} parameter(s) ({dm.Declaration}).");
            }
        }

        return mismatches;
    }

    private static bool HasSerializeFieldInDump(string[] dumpLines, int dumpLine1Based)
    {
        if (dumpLines.Length == 0 || dumpLine1Based <= 1 || dumpLine1Based > dumpLines.Length)
            return false;
        for (var idx = dumpLine1Based - 2; idx >= Math.Max(0, dumpLine1Based - 6); idx--)
        {
            var trimmed = dumpLines[idx].Trim();
            if (!trimmed.StartsWith("[", StringComparison.Ordinal))
                break;
            if (trimmed.Contains("SerializeField", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static void VerifyPrivateSetterAssignments(
        INamedTypeSymbol targetSymbol,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        HashSet<string> serializedBackingProps,
        List<string> mismatches)
    {
        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var readProps = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        var writtenProps = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);

        foreach (var idNode in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (model.GetSymbolInfo(idNode).Symbol is not IPropertySymbol prop)
                continue;
            if (!SymbolEqualityComparer.Default.Equals(prop.ContainingType, targetSymbol))
                continue;

            ExpressionSyntax exprNode = idNode;
            if (exprNode.Parent is MemberAccessExpressionSyntax ma && ma.Name == exprNode)
                exprNode = ma;
            var parent = exprNode.Parent;

            var isWrite = (parent is AssignmentExpressionSyntax assign && ReferenceEquals(assign.Left, exprNode))
                          || parent is PrefixUnaryExpressionSyntax
                          {
                              RawKind: (int)SyntaxKind.PreIncrementExpression
                              or (int)SyntaxKind.PreDecrementExpression,
                          }
                          || parent is PostfixUnaryExpressionSyntax
                          {
                              RawKind: (int)SyntaxKind.PostIncrementExpression
                              or (int)SyntaxKind.PostDecrementExpression,
                          };

            if (isWrite) writtenProps.Add(prop);
            else readProps.Add(prop);
        }

        foreach (var prop in targetSymbol.GetMembers().OfType<IPropertySymbol>())
        {
            if (prop.SetMethod is not { DeclaredAccessibility: Accessibility.Private, })
                continue;
            // Auto-property check: compiler-generated backing field exists on targetSymbol
            var backingField = targetSymbol.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, prop));
            if (backingField is null)
                continue;

            // Unity-serialized auto-properties ([field: SerializeField]) or initialized properties need no C# assignment.
            if (serializedBackingProps.Contains(prop.Name) ||
                backingField.GetAttributes().Any(a =>
                    string.Equals(a.AttributeClass?.Name, "SerializeField", StringComparison.Ordinal)) ||
                prop.DeclaringSyntaxReferences.Any(r =>
                    r.GetSyntax() is PropertyDeclarationSyntax { Initializer: not null, }))
            {
                continue;
            }

            if (readProps.Contains(prop) && !writtenProps.Contains(prop))
            {
                mismatches.Add(
                    $"Auto-property '{prop.Name}' has a private setter and is read, but is never assigned anywhere in Candidate.cs (check native writes to '<{prop.Name}>k__BackingField').");
            }
        }
    }

    private static bool IsImmediateRetAtRva(FileStream fs, IEnumerable<SectionHeader> sections, long rva)
    {
        if (rva <= 0)
            return false;

        Span<byte> instruction = stackalloc byte[3];
        foreach (var s in sections)
        {
            if (rva >= s.VirtualAddress && rva < (long)s.VirtualAddress + s.SizeOfRawData)
            {
                fs.Position = s.PointerToRawData + (rva - s.VirtualAddress);
                var available = (int)Math.Min(instruction.Length, s.VirtualAddress + (long)s.SizeOfRawData - rva);
                var read = fs.ReadAtLeast(instruction[..available], available, false);
                return instruction[..read] is [0xC3, ..,] or [0xF3, 0xC3, ..,] or [0xC2, 0x00, 0x00,];
            }
        }

        return false;
    }

    [GeneratedRegex("^<([^>]+)>k__BackingField$")]
    private static partial Regex BackingFieldRegex();
}
