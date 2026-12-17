using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction.Verification;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructionCheckService(
    ReconstructConfigResolver configResolver,
    ICandidateVerifier verifier)
{
    private readonly ReconstructConfigResolver _configResolver = configResolver;
    private readonly ICandidateVerifier _verifier = verifier;

    public CheckResult Check(
        string repoRoot,
        string fullType,
        string source,
        NativeFacts? facts,
        ExtraNativeFacts? extraFacts = null,
        string assembly = "Assembly-CSharp",
        string? backendOverride = null,
        string? managedDirOverride = null)
    {
        var config = _configResolver.LoadConfig(repoRoot);
        var backend = _configResolver.ResolveScriptingBackend(config, backendOverride);
        var cacheDir = _configResolver.ResolveReferenceCacheDir(repoRoot);

        if (backend == "mono")
        {
            var managedDir = !string.IsNullOrWhiteSpace(managedDirOverride)
                ? Path.GetFullPath(managedDirOverride)
                : _configResolver.ResolveManagedDir(config, repoRoot);

            return _verifier.CheckMono(new MonoVerificationOptions(
                FullType: fullType,
                Source: source,
                Assembly: assembly,
                ManagedDir: managedDir,
                ReferenceCacheDir: cacheDir));
        }

        return _verifier.CheckIl2Cpp(new Il2CppVerificationOptions(
            FullType: fullType,
            Source: source,
            Assembly: assembly,
            Il2CppDatabasePath: _configResolver.ResolveIl2CppDatabasePath(config, repoRoot),
            GameAssemblyPath: _configResolver.ResolveGameAssemblyPath(config, repoRoot),
            Cpp2IlOutputDir: _configResolver.ResolveCpp2IlOutputDir(config, repoRoot),
            ReferenceCacheDir: cacheDir,
            Facts: facts,
            ExtraFacts: extraFacts,
            IcfAliases: _configResolver.LoadIcfAliases(config),
            UserAssemblies: _configResolver.LoadUserAssemblies(config, assembly)));
    }
}
