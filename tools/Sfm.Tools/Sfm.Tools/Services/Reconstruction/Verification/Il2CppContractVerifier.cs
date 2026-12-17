using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class Il2CppContractVerifier(AttributeContractVerifier attributeVerifier)
{
    private readonly AttributeContractVerifier _attributeVerifier = attributeVerifier;

    public List<string> Verify(
        Il2CppIndex index,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string assembly,
        string cpp2ilOutputDir)
    {
        var mismatches = new List<string>();
        var symbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));
        if (symbol is null)
        {
            mismatches.Add($"Type '{fullType}' not found in candidate compilation (check namespace and class name).");
            return mismatches;
        }

        var typeId = index.FindRequiredTypeId(fullType, assembly);
        var members = MemberContractHelper.IndexCandidateMembers(symbol);

        foreach (var field in index.GetFields(typeId))
        {
            var fname = field.Name;
            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (!members.PropertiesByName.ContainsKey(propName) && !members.FieldsByName.ContainsKey(fname))
                    mismatches.Add($"Missing property '{propName}' (backing field '{fname}').");
            }
            else if (!fname.StartsWith("<", StringComparison.Ordinal) &&
                     !fname.StartsWith("$", StringComparison.Ordinal) &&
                     !fname.StartsWith("CS$<>", StringComparison.Ordinal) &&
                     !(symbol.TypeKind == TypeKind.Enum && string.Equals(fname, "value__", StringComparison.Ordinal)))
            {
                if (!members.FieldsByName.ContainsKey(fname) && !members.EventsByName.ContainsKey(fname))
                    mismatches.Add($"Missing field '{fname}' ({field.Declaration}).");
            }
        }

        // Verify all non-compiler-generated custom attributes (plus [Serializable] / [NonSerialized])
        // against the reference Cpp2IL assembly metadata, including auto-property [field: ...] attributes.
        var serializedBackingProps = _attributeVerifier.Verify(
            cpp2ilOutputDir, assembly, fullType, symbol, mismatches);

        // Detect private-setter auto-properties that are read inside Candidate.cs without ever being assigned
        MemberContractHelper.VerifyPrivateSetterAssignments(symbol, compilation, syntaxTree, serializedBackingProps, mismatches);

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
            if (!members.Methods.Contains((mName, paramCount)) &&
                !(lastDot > 0 && members.Methods.Contains((memberName, paramCount))))
            {
                mismatches.Add($"Missing method '{mName}' with {paramCount} parameter(s) ({dm.Declaration}).");
            }
        }

        return mismatches;
    }
}
