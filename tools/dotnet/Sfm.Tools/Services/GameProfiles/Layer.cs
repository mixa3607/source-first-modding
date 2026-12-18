using Sfm.Tools.Services.GameProfiles.Manifest;

namespace Sfm.Tools.Services.GameProfiles;

public sealed class Layer
{
    public required string Name { get; set; }
    public string? Root { get; set; }
    public required List<Operation> Operations { get; set; }
    public bool Disabled { get; set; }
}
