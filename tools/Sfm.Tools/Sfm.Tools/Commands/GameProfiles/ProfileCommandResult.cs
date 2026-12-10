using Sfm.Tools.Commands.GameProfiles.Profile;

namespace Sfm.Tools.Commands.GameProfiles;

public sealed record ProfileCommandResult(
    ProfileCommandStatus Status,
    int? Pid,
    string RunDir,
    ProfilePrepareDiff? Diff = null);
