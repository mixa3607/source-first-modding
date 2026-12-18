using AsmResolver.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class MonoContractVerifier(MemberContractVerifier contractVerifier)
{
    private readonly MemberContractVerifier _contractVerifier = contractVerifier;

    public List<string> Verify(
        string managedDir,
        TypeDefinition refType,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string assembly = "Assembly-CSharp")
    {
        var fields = new List<ExpectedFieldContract>();
        foreach (var field in refType.Fields)
        {
            var fname = field.Name?.Value ?? "";
            if (string.IsNullOrEmpty(fname))
                continue;

            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (!TypeNameHelper.IsValidCSharpIdentifier(propName))
                    continue;
            }
            else if (!fname.StartsWith('<') &&
                     !fname.StartsWith('$') &&
                     !fname.StartsWith("CS$<>", StringComparison.Ordinal) &&
                     !TypeNameHelper.IsValidCSharpIdentifier(fname))
            {
                continue;
            }

            fields.Add(new ExpectedFieldContract(fname, $"{field.Signature?.FieldType} {fname}"));
        }

        var methods = new List<ExpectedMethodContract>();
        foreach (var method in refType.Methods)
        {
            // Skip PrivateScope (obfuscator proxy thunks like ConfuserEx $PST06000...) and non-C#-identifier names.
            if (MonoProxyResolver.IsPrivateScope(method))
                continue;

            var mName = method.Name?.Value ?? "";
            if (string.IsNullOrEmpty(mName) || !TypeNameHelper.IsValidCSharpMethodName(mName))
                continue;

            methods.Add(new ExpectedMethodContract(mName, method.Parameters.Count, method.Signature?.ToString() ?? ""));
        }

        var expected = new ExpectedMemberContract(fields, methods, refType.IsEnum);
        return _contractVerifier.Verify(expected, fullType, compilation, syntaxTree, managedDir, assembly);
    }
}
