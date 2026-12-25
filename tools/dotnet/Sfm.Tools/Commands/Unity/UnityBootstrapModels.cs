using JetBrains.Annotations;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record LocalAssemblyRebindReport(string Name, UnityRebindResult Summary);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapPrepareResult(
    int PrimaryScriptsCopied,
    int PrimaryScriptsSkipped,
    List<string> LocalAssembliesInstalled,
    List<string> ExternalPluginsReplaced,
    int PackagesMerged,
    List<string> PluginsRemoved,
    List<LocalAssemblyRebindReport> LocalRebinds,
    AudioMixerParamRecoveryResult? AudioMixerParams = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapResolvePackagesResult(
    int UnityExitCode,
    int PackageCacheEntries);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapRebindPhaseResult(
    List<UnpackUnityPackageResult> UnpackedResources,
    UnityRebindResult? Report,
    UnityRebindResult? RelaxedReport,
    List<string> PluginsRemoved,
    List<ShadowedResourceWarning> ShadowedResources,
    ShaderOverlayResult? ShaderOverlay = null,
    List<RemainingDummyShader>? RemainingDummyShaders = null,
    ComputeOverlayResult? ComputeOverlay = null,
    List<RemainingDummyCompute>? RemainingDummyComputes = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapCompileLogReport(
    int UnityExitCode,
    int Errors,
    int Warnings,
    List<UnityLogError> SampleErrors)
{
    public bool Succeeded => UnityExitCode == 0 && Errors == 0;
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapSummary(
    string TargetDir,
    string Phase,
    bool DryRun,
    string? UnityExe,
    BootstrapPrepareResult? Prepare,
    BootstrapResolvePackagesResult? ResolvePackages,
    BootstrapRebindPhaseResult? Rebind,
    BootstrapCompileLogReport? VerifyCompile,
    long DurationMs);
