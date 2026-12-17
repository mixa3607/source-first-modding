using JetBrains.Annotations;

namespace Sfm.Tools.Services.GameProfiles.Manifest;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LayerManifest
{
    public required string Name { get; set; }
    public string? Root { get; set; }
    public required List<Operation> Operations { get; set; }
}
