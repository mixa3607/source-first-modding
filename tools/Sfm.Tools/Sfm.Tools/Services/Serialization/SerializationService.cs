using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Sfm.Tools.Services.Serialization;

public class SerializationService : ISerializationService
{
    private readonly ILogger<SerializationService> _logger;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ISerializer _yamlSerializer;

    public SerializationService(ILogger<SerializationService> logger)
    {
        _logger = logger;
        _jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            Converters =
            {
                new JsonStringEnumConverter(),
            },
        };
        _yamlSerializer = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();
    }

    public T Deserialize<T>(string input, SerializationFormat format = SerializationFormat.Auto)
    {
        if (format is SerializationFormat.Auto or SerializationFormat.Yaml)
        {
            _logger.LogDebug("Converting YAML input to JSON");
            input = ConvertToJson(input);
        }

        return JsonSerializer.Deserialize<T>(input, _jsonOptions)!;
    }

    public string Serialize(object data, SerializationFormat format = SerializationFormat.Auto)
    {
        var output = format is SerializationFormat.Yaml
            ? _yamlSerializer.Serialize(data)
            : JsonSerializer.Serialize(data, _jsonOptions);

        return output.Trim();
    }

    private string ConvertToJson(string input)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(input));
        if (yaml.Documents.Count != 1)
        {
            throw new ArgumentException("YAML input must contain exactly one document", nameof(input));
        }

        var output = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(output);
        WriteJson(writer, yaml.Documents[0].RootNode);
        writer.Flush();
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static void WriteJson(Utf8JsonWriter writer, YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                writer.WriteStartObject();
                foreach (var (key, value) in mapping.Children)
                {
                    if (key is not YamlScalarNode { Value: { } keyValue, })
                    {
                        throw new ArgumentException("YAML mapping keys must be strings");
                    }

                    writer.WritePropertyName(keyValue);
                    WriteJson(writer, value);
                }

                writer.WriteEndObject();
                return;

            case YamlSequenceNode sequence:
                writer.WriteStartArray();
                foreach (var child in sequence.Children)
                {
                    WriteJson(writer, child);
                }

                writer.WriteEndArray();
                return;

            case YamlScalarNode scalar:
                WriteJsonScalar(writer, scalar);
                return;

            default:
                throw new ArgumentException($"YAML node type {node.GetType().Name} cannot be represented in JSON");
        }
    }

    private static void WriteJsonScalar(Utf8JsonWriter writer, YamlScalarNode scalar)
    {
        var value = scalar.Value;
        if (value is null || (scalar.Style == ScalarStyle.Plain && value is "null" or "~"))
        {
            writer.WriteNullValue();
            return;
        }

        if (scalar.Style == ScalarStyle.Plain && bool.TryParse(value, out var boolean))
        {
            writer.WriteBooleanValue(boolean);
            return;
        }

        if (scalar.Style == ScalarStyle.Plain && IsJsonNumber(value))
        {
            writer.WriteRawValue(value, true);
            return;
        }

        writer.WriteStringValue(value);
    }

    private static bool IsJsonNumber(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
