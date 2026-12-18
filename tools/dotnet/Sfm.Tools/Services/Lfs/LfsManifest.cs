using JetBrains.Annotations;

namespace Sfm.Tools.Services.Lfs;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LfsManifest
{
    public List<LfsArchiveEntry> Archives { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LfsArchiveEntry
{
    public string Name { get; set; } = "";
    public string Archive { get; set; } = "";
    public string Source { get; set; } = "";
}

public sealed class ResolvedLfsArchive
{
    public required string Name { get; init; }
    public required string ArchiveRelativePath { get; init; }
    public required string SourceRelativePath { get; init; }
    public required string ArchiveFullPath { get; init; }
    public required string SourceFullPath { get; init; }
}
