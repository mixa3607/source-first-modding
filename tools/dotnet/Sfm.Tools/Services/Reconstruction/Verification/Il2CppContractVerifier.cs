using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Il2Cpp;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class Il2CppContractVerifier(MemberContractVerifier contractVerifier)
{
    private readonly MemberContractVerifier _contractVerifier = contractVerifier;

    public List<string> Verify(
        Il2CppIndex index,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string assembly,
        string cpp2ilOutputDir)
    {
        var typeId = index.FindRequiredTypeId(fullType, assembly);

        var fields = index.GetFields(typeId)
            .Select(f => new ExpectedFieldContract(f.Name, f.Declaration))
            .ToList();

        var methods = new List<ExpectedMethodContract>();
        foreach (var dm in index.GetDumpMethods(typeId))
        {
            var parsed = Il2CppIndex.ParseDumpMethodDeclaration(dm.Declaration);
            if (parsed is null)
                continue;
            methods.Add(new ExpectedMethodContract(parsed.Value.Name, parsed.Value.ParamCount, dm.Declaration));
        }

        var expected = new ExpectedMemberContract(fields, methods, IsEnum: false);
        return _contractVerifier.Verify(expected, fullType, compilation, syntaxTree, cpp2ilOutputDir, assembly);
    }
}
