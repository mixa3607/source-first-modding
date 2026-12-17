using AsmResolver.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class MonoContractVerifier(AttributeContractVerifier attributeVerifier)
{
    private readonly AttributeContractVerifier _attributeVerifier = attributeVerifier;

    public List<string> Verify(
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

        var members = MemberContractHelper.IndexCandidateMembers(symbol);

        foreach (var field in refType.Fields)
        {
            var fname = field.Name?.Value ?? "";
            if (string.IsNullOrEmpty(fname))
                continue;

            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (!TypeNameHelper.IsValidCSharpIdentifier(propName))
                    continue;
                if (!members.PropertiesByName.ContainsKey(propName) && !members.FieldsByName.ContainsKey(fname))
                    mismatches.Add($"Missing property '{propName}' (backing field '{fname}').");
            }
            else if (!fname.StartsWith("<", StringComparison.Ordinal) &&
                     !fname.StartsWith("$", StringComparison.Ordinal) &&
                     !fname.StartsWith("CS$<>", StringComparison.Ordinal) &&
                     !(refType.IsEnum && string.Equals(fname, "value__", StringComparison.Ordinal)))
            {
                if (!TypeNameHelper.IsValidCSharpIdentifier(fname))
                    continue;
                if (!members.FieldsByName.ContainsKey(fname) && !members.EventsByName.ContainsKey(fname))
                    mismatches.Add($"Missing field '{fname}' ({field.Signature?.FieldType} {fname}).");
            }
        }

        // Verify all non-compiler-generated custom attributes (plus [Serializable] / [NonSerialized])
        // against the reference Mono assembly metadata, including auto-property [field: ...] attributes.
        var serializedBackingProps = _attributeVerifier.Verify(
            managedDir, assembly, fullType, symbol, mismatches);

        // Detect private-setter auto-properties that are read inside Candidate.cs without ever being assigned.
        MemberContractHelper.VerifyPrivateSetterAssignments(symbol, compilation, syntaxTree, serializedBackingProps, mismatches);

        foreach (var method in refType.Methods)
        {
            // Skip PrivateScope (obfuscator proxy thunks like ConfuserEx $PST06000...) and non-C#-identifier names.
            if (MonoProxyResolver.IsPrivateScope(method))
                continue;

            var mName = method.Name?.Value ?? "";
            if (string.IsNullOrEmpty(mName) || mName == ".cctor")
                continue;
            if (!TypeNameHelper.IsValidCSharpMethodName(mName))
                continue;

            var lastDot = mName.LastIndexOf('.');
            var memberName = lastDot >= 0 ? mName[(lastDot + 1)..] : mName;
            if (memberName.Contains('<') || memberName.Contains('>'))
                continue;

            var paramCount = method.Parameters.Count;
            if (!members.Methods.Contains((mName, paramCount)) &&
                !(lastDot > 0 && members.Methods.Contains((memberName, paramCount))))
            {
                mismatches.Add($"Missing method '{mName}' with {paramCount} parameter(s) ({method.Signature}).");
            }
        }

        return mismatches;
    }
}
