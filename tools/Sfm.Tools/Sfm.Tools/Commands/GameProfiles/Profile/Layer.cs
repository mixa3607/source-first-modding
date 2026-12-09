using Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

namespace Sfm.Tools.Commands.GameProfiles.Profile;

public sealed class Layer
{
    public required string Name { get; set; }
    public string? Root { get; set; }
    public required List<Operation> Operations { get; set; }
    public bool Disabled { get; set; }
}
