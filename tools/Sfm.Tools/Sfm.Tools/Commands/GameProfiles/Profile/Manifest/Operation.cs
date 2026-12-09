using System.Text.Json.Serialization;

namespace Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

public sealed class Operation
{
    public required OperationMode Mode { get; set; }
    public required string Path { get; set; }

    [JsonPropertyName("bepinexConfigSet")]
    public Dictionary<string, Dictionary<string, string>>? BepInExConfigSet { get; set; }
}
