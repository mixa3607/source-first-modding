namespace Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

public sealed class LayerManifest
{
    public required string Name { get; set; }
    public string? Root { get; set; }
    public required List<Operation> Operations { get; set; }
}
