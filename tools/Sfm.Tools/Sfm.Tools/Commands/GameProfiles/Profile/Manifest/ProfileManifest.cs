using JetBrains.Annotations;

namespace Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ProfileManifest
{
    public required List<ProfileLayerManifest> Layers { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ProfileLayerManifest
{
    public string? From { get; set; }
    public bool Disabled { get; set; }
    public string? Name { get; set; }
    public string? Root { get; set; }
    public List<Operation>? Operations { get; set; }
}
