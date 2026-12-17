using JetBrains.Annotations;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Triage;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageRecoveryInfo(
    int FlaggedMethods,
    int DecompilerExceptions,
    int StackImbalances,
    int NativeEhHandlers,
    Dictionary<string, int> Issues);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageTypeEntry(
    string FullType,
    string RelativePath,
    int Tier,
    int Score,
    bool Reconstructable,
    string? Kind,
    int? RvaMethodCount,
    int CompileErrorCount,
    Dictionary<string, int> CompileErrorCodes,
    Dictionary<string, int> Artifacts,
    TriageRecoveryInfo? RecoveryReport);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageRecommendedTypes(
    List<string> Tier1,
    List<string> Tier2);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageSummary(
    int TotalFiles,
    int ReconstructableTypes,
    int NonReconstructableSkipped,
    int Tier1Critical,
    int Tier2High,
    int Tier3Clean,
    int TotalCompileErrors,
    int TotalArtifactHits,
    int TotalRecoveryFlaggedMethods,
    Dictionary<string, int> CompileErrorsByCode,
    Dictionary<string, int> ArtifactsByRule,
    Dictionary<string, int> RecoveryIssuesByCode);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageReport(
    string Assembly,
    string Backend,
    string ProjectPath,
    bool RecoveryReportUsed,
    bool Il2CppMetadataUsed,
    TriageSummary Summary,
    TriageRecommendedTypes RecommendedTypes,
    List<TriageTypeEntry> Types);

public sealed record TriageAnalysisOptions(
    string Assembly,
    string Backend,
    LoadedProject LoadedProject,
    IReadOnlyDictionary<string, Cpp2IlRecoveryTypeInfo>? RecoveryByMetadataType = null,
    Il2CppIndex? Il2CppIndex = null,
    bool IncludeClean = false,
    bool IncludeNonReconstructable = false,
    int? Top = null);
