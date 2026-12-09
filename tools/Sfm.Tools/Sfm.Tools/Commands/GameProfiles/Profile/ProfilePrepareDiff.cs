namespace Sfm.Tools.Commands.GameProfiles.Profile;

public sealed record ProfilePrepareDiff(
    int UnchangedFiles,
    int CopiedFiles,
    int HardlinkedFiles,
    int PatchedConfigs,
    int ExtraEntries);
