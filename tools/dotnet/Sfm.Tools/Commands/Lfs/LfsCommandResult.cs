using JetBrains.Annotations;
using Sfm.Tools.Services.Lfs;

namespace Sfm.Tools.Commands.Lfs;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LfsCommandResult
{
    public required string Command { get; init; }
    public required List<LfsArchiveResult> Archives { get; init; }
}
