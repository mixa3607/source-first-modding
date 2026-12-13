using AsmResolver.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class MonoContractVerifier
{
    public static List<string> Verify(
        string repoRoot,
        string managedDir,
        TypeDefinition refType,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string assembly = "Assembly-CSharp")
    {
        var mismatches = new List<string>();
        var symbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));
        if (symbol is null)
        {
            mismatches.Add($"Type '{fullType}' not found in candidate compilation (check namespace and class name).");
            return mismatches;
        }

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

        foreach (var field in refType.Fields)
        {
            var fname = field.Name?.Value ?? "";
            if (string.IsNullOrEmpty(fname))
                continue;

            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (!MonoCilFactExtractor.IsValidCSharpIdentifier(propName))
                    continue;
                if (!candidatePropsByName.ContainsKey(propName) && !candidateFieldsByName.ContainsKey(fname))
                    mismatches.Add($"Missing property '{propName}' (backing field '{fname}').");
            }
            else if (!fname.StartsWith("<", StringComparison.Ordinal) &&
                     !fname.StartsWith("$", StringComparison.Ordinal) &&
                     !fname.StartsWith("CS$<>", StringComparison.Ordinal) &&
                     !(refType.IsEnum && string.Equals(fname, "value__", StringComparison.Ordinal)))
            {
                if (!MonoCilFactExtractor.IsValidCSharpIdentifier(fname))
                    continue;
                if (!candidateFieldsByName.ContainsKey(fname) && !candidateEventsByName.ContainsKey(fname))
                    mismatches.Add($"Missing field '{fname}' ({field.Signature?.FieldType} {fname}).");
            }
        }

        // Verify all non-compiler-generated custom attributes (plus [Serializable] / [NonSerialized])
        // against the reference Mono assembly metadata, including auto-property [field: ...] attributes.
        var serializedBackingProps = AttributeContractVerifier.Verify(
            repoRoot, assembly, fullType, symbol, mismatches, managedDir);

        // Detect private-setter auto-properties that are read inside Candidate.cs without ever being assigned.
        ContractVerifier.VerifyPrivateSetterAssignments(symbol, compilation, syntaxTree, serializedBackingProps, mismatches);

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

        foreach (var method in refType.Methods)
        {
            // Skip PrivateScope (obfuscator proxy thunks like ConfuserEx $PST06000...) and non-C#-identifier names.
            if (MonoCilFactExtractor.IsPrivateScope(method))
                continue;

            var mName = method.Name?.Value ?? "";
            if (string.IsNullOrEmpty(mName) || mName == ".cctor")
                continue;
            if (!MonoCilFactExtractor.IsValidCSharpMethodName(mName))
                continue;

            var lastDot = mName.LastIndexOf('.');
            var memberName = lastDot >= 0 ? mName[(lastDot + 1)..] : mName;
            if (memberName.Contains('<') || memberName.Contains('>'))
                continue;

            var paramCount = method.Parameters.Count;
            if (!candidateMethods.Contains((mName, paramCount)) &&
                !(lastDot > 0 && candidateMethods.Contains((memberName, paramCount))))
            {
                mismatches.Add($"Missing method '{mName}' with {paramCount} parameter(s) ({method.Signature}).");
            }
        }

        return mismatches;
    }
}
