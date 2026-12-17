using JetBrains.Annotations;

namespace Sfm.Tools.Services.GameProfiles;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProfilePrepareDiff(
    int UnchangedFiles,
    int CopiedFiles,
    int PatchedConfigs,
    int ExtraEntries);
