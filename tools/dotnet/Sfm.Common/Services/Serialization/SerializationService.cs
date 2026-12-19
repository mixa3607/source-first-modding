using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Config;

namespace Sfm.Common.Services.Serialization;

public class SerializationService(ILogger<SerializationService> logger)
{
    private readonly ILogger<SerializationService> _logger = logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters =
        {
            new JsonStringEnumConverter(),
        },
    };

    public T DeserializeYaml<T>(string input)
    {
        _logger.LogDebug("Converting YAML input to JSON");
        var node = YamlJsonConverter.ParseYamlNode(input)
            ?? throw new ArgumentException("YAML input must contain a document", nameof(input));
        return node.Deserialize<T>(JsonOptions)!;
    }

    public T DeserializeJson<T>(string input) =>
        JsonSerializer.Deserialize<T>(input, JsonOptions)!;

    public string Serialize(object data) => JsonSerializer.Serialize(data, JsonOptions).Trim();
}
