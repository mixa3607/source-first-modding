namespace Sfm.Tools.Commands.GameProfiles.Profile;

public sealed record ProfilePrepareDiff(
    int UnchangedFiles,
    int CopiedFiles,
    int PatchedConfigs,
    int ExtraEntries);
