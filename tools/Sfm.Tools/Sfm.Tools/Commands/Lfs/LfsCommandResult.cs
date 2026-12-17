using JetBrains.Annotations;

namespace Sfm.Tools.Commands.Lfs;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LfsCommandResult
{
    public required string Command { get; init; }
    public required List<LfsArchiveResult> Archives { get; init; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LfsArchiveResult
{
    public required string Name { get; init; }
    public required string Status { get; init; }
    public required string Archive { get; init; }
    public required string Source { get; init; }
    public string? Action { get; init; }
    public int? FileCount { get; init; }
    public long? TotalBytes { get; init; }
    public List<string>? Added { get; init; }
    public List<string>? Modified { get; init; }
    public List<string>? Deleted { get; init; }
    public List<string>? Extra { get; init; }
    public string? Message { get; init; }
}
