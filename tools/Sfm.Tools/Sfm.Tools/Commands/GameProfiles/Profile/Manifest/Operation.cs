using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class Operation
{
    public required OperationMode Mode { get; set; }
    public required string Path { get; set; }

    [JsonPropertyName("bepinexConfigSet")]
    public Dictionary<string, Dictionary<string, string>>? BepInExConfigSet { get; set; }
}
