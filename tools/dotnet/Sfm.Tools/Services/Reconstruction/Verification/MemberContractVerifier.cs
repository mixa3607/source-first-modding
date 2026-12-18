using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed record ExpectedFieldContract(string Name, string Description);

internal sealed record ExpectedMethodContract(string Name, int ParamCount, string Description);

internal sealed record ExpectedMemberContract(
    IReadOnlyList<ExpectedFieldContract> Fields,
    IReadOnlyList<ExpectedMethodContract> Methods,
    bool IsEnum);

internal sealed class MemberContractVerifier(AttributeContractVerifier attributeVerifier)
{
    private readonly AttributeContractVerifier _attributeVerifier = attributeVerifier;

    public List<string> Verify(
        ExpectedMemberContract expected,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string refDir,
        string assembly)
    {
        var mismatches = new List<string>();
        var symbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));
        if (symbol is null)
        {
            mismatches.Add($"Type '{fullType}' not found in candidate compilation (check namespace and class name).");
            return mismatches;
        }

        var members = MemberContractHelper.IndexCandidateMembers(symbol);
        var isEnum = expected.IsEnum || symbol.TypeKind == TypeKind.Enum;

        foreach (var field in expected.Fields)
        {
            var fname = field.Name;
            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (!members.PropertiesByName.ContainsKey(propName) && !members.FieldsByName.ContainsKey(fname))
                    mismatches.Add($"Missing property '{propName}' (backing field '{fname}').");
            }
            else if (!fname.StartsWith('<') &&
                     !fname.StartsWith('$') &&
                     !fname.StartsWith("CS$<>", StringComparison.Ordinal) &&
                     !(isEnum && string.Equals(fname, "value__", StringComparison.Ordinal)))
            {
                if (!members.FieldsByName.ContainsKey(fname) && !members.EventsByName.ContainsKey(fname))
                    mismatches.Add($"Missing field '{fname}' ({field.Description}).");
            }
        }

        // Verify all non-compiler-generated custom attributes (plus [Serializable] / [NonSerialized])
        // against the reference assembly metadata, including auto-property [field: ...] attributes.
        var serializedBackingProps = _attributeVerifier.Verify(
            refDir, assembly, fullType, symbol, mismatches);

        // Detect private-setter auto-properties that are read inside Candidate.cs without ever being assigned.
        MemberContractHelper.VerifyPrivateSetterAssignments(symbol, compilation, syntaxTree, serializedBackingProps, mismatches);

        foreach (var method in expected.Methods)
        {
            var mName = method.Name;
            var lastDot = mName.LastIndexOf('.');
            var memberName = lastDot >= 0 ? mName[(lastDot + 1)..] : mName;
            if (mName == ".cctor" || memberName.Contains('<') || memberName.Contains('>'))
                continue;
            if (!members.Methods.Contains((mName, method.ParamCount)) &&
                !(lastDot > 0 && members.Methods.Contains((memberName, method.ParamCount))))
            {
                mismatches.Add($"Missing method '{mName}' with {method.ParamCount} parameter(s) ({method.Description}).");
            }
        }

        return mismatches;
    }
}
