using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Sfm.Common.Services.Config;

public static partial class YamlJsonConverter
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ISerializer YamlSerializer = new SerializerBuilder()
        .DisableAliases()
        .Build();

    [GeneratedRegex(@"^[+-]?[0-9]+$")]
    private static partial Regex PlainIntegerRegex();

    [GeneratedRegex(@"^[+-]?(?:\.[0-9]+|[0-9]+(?:\.[0-9]*)?)(?:[eE][+-]?[0-9]+)?$")]
    private static partial Regex PlainFloatRegex();

    public static JsonNode? ParseYamlNode(string yamlText, string sourceLabel = "input")
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yamlText));
        }
        catch (YamlException ex)
        {
            throw new ConfigUsageException($"Invalid YAML in '{sourceLabel}': {ex.Message}", ex);
        }

        if (stream.Documents.Count == 0)
        {
            return null;
        }

        if (stream.Documents.Count > 1)
        {
            throw new ConfigUsageException($"YAML input '{sourceLabel}' must contain at most one document.");
        }

        return ConvertNode(stream.Documents[0].RootNode, sourceLabel);
    }

    public static JsonObject ParseYamlObject(string yamlText, string sourceLabel)
    {
        var node = ParseYamlNode(yamlText, sourceLabel);
        if (node is null)
        {
            return new JsonObject();
        }

        if (node is not JsonObject obj)
        {
            throw new ConfigUsageException($"Configuration file '{sourceLabel}' must have a YAML mapping at root.");
        }

        return obj;
    }

    public static void MergeInto(JsonObject target, JsonObject overlay)
    {
        foreach (var (key, overlayValue) in overlay)
        {
            if (overlayValue is JsonObject overlayObj
                && target.TryGetPropertyValue(key, out var existingValue)
                && existingValue is JsonObject targetObj)
            {
                MergeInto(targetObj, overlayObj);
            }
            else
            {
                target[key] = overlayValue?.DeepClone();
            }
        }
    }

    public static string ToJsonString(JsonNode? node)
    {
        return JsonSerializer.Serialize(node, IndentedJsonOptions);
    }

    public static string ToYamlString(JsonNode? node)
    {
        if (node is null)
        {
            return "null";
        }

        var clr = ToClrObject(node);
        return YamlSerializer.Serialize(clr).TrimEnd('\r', '\n');
    }

    public static bool TryFormatRaw(JsonNode? node, string selector, out IReadOnlyList<string> lines)
    {
        if (node is null)
        {
            throw new ConfigQueryException($"Value at '{selector}' is null.");
        }

        switch (node)
        {
            case JsonValue scalar:
                lines = [FormatRawScalar(scalar)];
                return true;

            case JsonArray array:
            {
                var result = new List<string>(array.Count);
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is not JsonValue elemScalar)
                    {
                        throw new ConfigQueryException(
                            $"Cannot format '{selector}' as raw: array element [{i}] is null or not a scalar. Use '--format json' or '--format yaml'.");
                    }

                    var text = FormatRawScalar(elemScalar);
                    if (text.Contains('\n') || text.Contains('\r'))
                    {
                        throw new ConfigQueryException(
                            $"Cannot format '{selector}' as raw: array element [{i}] contains newline characters. Use '--format json' or '--format yaml'.");
                    }

                    result.Add(text);
                }

                lines = result;
                return true;
            }

            case JsonObject:
                throw new ConfigQueryException(
                    $"Cannot format object at '{selector}' as raw. Use '--format json' or '--format yaml'.");

            default:
                throw new ConfigQueryException($"Unsupported value type at '{selector}'.");
        }
    }

    private static JsonObject ConvertMapping(YamlMappingNode mapping, string sourceLabel)
    {
        var obj = new JsonObject();
        foreach (var (keyNode, valueNode) in mapping.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } key })
            {
                throw new ConfigUsageException($"YAML mapping keys in '{sourceLabel}' must be strings.");
            }

            if (obj.ContainsKey(key))
            {
                throw new ConfigUsageException($"Duplicate YAML key '{key}' in '{sourceLabel}'.");
            }

            obj[key] = ConvertNode(valueNode, sourceLabel);
        }

        return obj;
    }

    private static JsonNode? ConvertNode(YamlNode node, string sourceLabel)
    {
        return node switch
        {
            YamlMappingNode mapping => ConvertMapping(mapping, sourceLabel),
            YamlSequenceNode sequence => ConvertSequence(sequence, sourceLabel),
            YamlScalarNode scalar => ConvertScalar(scalar),
            _ => throw new ConfigUsageException($"Unsupported YAML node '{node.GetType().Name}' in '{sourceLabel}'."),
        };
    }

    private static JsonArray ConvertSequence(YamlSequenceNode sequence, string sourceLabel)
    {
        var arr = new JsonArray();
        foreach (var child in sequence.Children)
        {
            arr.Add(ConvertNode(child, sourceLabel));
        }

        return arr;
    }

    private static JsonNode? ConvertScalar(YamlScalarNode scalar)
    {
        var value = scalar.Value;
        if (scalar.Style != ScalarStyle.Plain)
        {
            return JsonValue.Create(value ?? string.Empty);
        }

        if (IsPlainNull(value))
        {
            return null;
        }

        if (value is "true" or "True" or "TRUE")
        {
            return JsonValue.Create(true);
        }

        if (value is "false" or "False" or "FALSE")
        {
            return JsonValue.Create(false);
        }

        if (PlainIntegerRegex().IsMatch(value!)
            && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var intVal))
        {
            return JsonValue.Create(intVal);
        }

        if ((value!.Contains('.') || value.Contains('e') || value.Contains('E'))
            && PlainFloatRegex().IsMatch(value)
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal)
            && double.IsFinite(dblVal))
        {
            return JsonValue.Create(dblVal);
        }

        return JsonValue.Create(value);
    }

    private static bool IsPlainNull(string? value)
    {
        return value is null or "" or "null" or "Null" or "NULL" or "~";
    }

    private static string FormatRawScalar(JsonValue scalar)
    {
        return scalar.GetValueKind() switch
        {
            JsonValueKind.String => scalar.GetValue<string>(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => scalar.ToJsonString(),
            JsonValueKind.Null => throw new ConfigQueryException("Value is null."),
            _ => scalar.ToJsonString(),
        };
    }

    private static object? ToClrObject(JsonNode? node)
    {
        return node switch
        {
            null => null,
            JsonObject obj => obj.ToDictionary(kvp => kvp.Key, kvp => ToClrObject(kvp.Value), StringComparer.Ordinal),
            JsonArray arr => arr.Select(ToClrObject).ToList(),
            JsonValue val => ToClrScalar(val),
            _ => null,
        };
    }

    private static object? ToClrScalar(JsonValue val)
    {
        return val.GetValueKind() switch
        {
            JsonValueKind.String => val.GetValue<string>(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Number => val.TryGetValue<long>(out var l)
                ? l
                : val.TryGetValue<double>(out var d)
                    ? d
                    : val.TryGetValue<JsonElement>(out var el)
                        ? el.TryGetInt64(out var elLong) ? elLong : el.GetDouble()
                        : val.ToJsonString(),
            _ => val.ToJsonString(),
        };
    }
}
