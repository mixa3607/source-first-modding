using JetBrains.Annotations;

namespace Sfm.Tools.Commands.GameProfiles.Profile;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProfilePrepareDiff(
    int UnchangedFiles,
    int CopiedFiles,
    int PatchedConfigs,
    int ExtraEntries);
