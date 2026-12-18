using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Config;

namespace Sfm.Common.Services.Serialization;

public class SerializationService : ISerializationService
{
    private readonly ILogger<SerializationService> _logger;
    private readonly JsonSerializerOptions _jsonOptions;

    public SerializationService(ILogger<SerializationService> logger)
    {
        _logger = logger;
        _jsonOptions = new JsonSerializerOptions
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
    }

    public T Deserialize<T>(string input, SerializationFormat format = SerializationFormat.Auto)
    {
        if (format is SerializationFormat.Auto or SerializationFormat.Yaml)
        {
            _logger.LogDebug("Converting YAML input to JSON");
            var node = YamlJsonConverter.ParseYamlNode(input)
                ?? throw new ArgumentException("YAML input must contain a document", nameof(input));
            return node.Deserialize<T>(_jsonOptions)!;
        }

        return JsonSerializer.Deserialize<T>(input, _jsonOptions)!;
    }

    public string Serialize(object data) => JsonSerializer.Serialize(data, _jsonOptions).Trim();
}
