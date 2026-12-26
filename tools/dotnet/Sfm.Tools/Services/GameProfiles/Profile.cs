namespace Sfm.Tools.Services.GameProfiles;

public sealed class Profile
{
    public IReadOnlyList<string> ExeArgs { get; init; } = [];
    public required List<Layer> Layers { get; set; }
}
