using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Lowering;

public interface ILoweredAssemblyVerifier
{
    IReadOnlyList<string> VerifySemantics(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        string dummyDllDir,
        string assemblyName);
}

internal sealed class LoweredAssemblyVerifier : ILoweredAssemblyVerifier
{
    public IReadOnlyList<string> VerifySemantics(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        string dummyDllDir,
        string assemblyName)
    {
        var fullDummyDir = Path.GetFullPath(dummyDllDir);
        if (!Directory.Exists(fullDummyDir))
            throw new DirectoryNotFoundException($"DummyDll directory not found: '{fullDummyDir}'.");

        var targetDll = assemblyName + ".dll";
        var dummyDlls = Directory.EnumerateFiles(fullDummyDir, "*.dll")
            .OrderBy(p => p, StringComparer.Ordinal)
            .Where(dll => !string.Equals(Path.GetFileName(dll), targetDll, StringComparison.OrdinalIgnoreCase));
        var refs = RoslynReferenceLoader.LoadBclAndPatchedReferences(dummyDlls);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            refs,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: true,
                concurrentBuild: true,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default));

        return compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();
    }
}
