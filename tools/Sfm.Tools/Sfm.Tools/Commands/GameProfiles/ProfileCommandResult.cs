using JetBrains.Annotations;
using Sfm.Tools.Commands.GameProfiles.Profile;

namespace Sfm.Tools.Commands.GameProfiles;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProfileCommandResult(
    ProfileCommandStatus Status,
    int? Pid,
    string RunDir,
    ProfilePrepareDiff? Diff = null);
