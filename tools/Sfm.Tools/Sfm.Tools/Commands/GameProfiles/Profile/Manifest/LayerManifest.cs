using JetBrains.Annotations;

namespace Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LayerManifest
{
    public required string Name { get; set; }
    public string? Root { get; set; }
    public required List<Operation> Operations { get; set; }
}
