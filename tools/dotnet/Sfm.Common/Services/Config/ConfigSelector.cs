using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Sfm.Common.Services.Config;

public readonly record struct ConfigPathSegment(string? PropertyName, int? ArrayIndex)
{
    public bool IsArrayIndex => ArrayIndex.HasValue;

    public static ConfigPathSegment Property(string name) => new(name, null);

    public static ConfigPathSegment Index(int index) => new(null, index);
}

public sealed class ConfigSelector
{
    public string Raw { get; }

    public IReadOnlyList<ConfigPathSegment> Segments { get; }

    private ConfigSelector(string raw, IReadOnlyList<ConfigPathSegment> segments)
    {
        Raw = raw;
        Segments = segments;
    }

    public static ConfigSelector Parse(string? input)
    {
        var raw = input ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || raw == ".")
        {
            return new ConfigSelector(raw, []);
        }

        var segments = new List<ConfigPathSegment>();
        var pos = 0;
        var len = raw.Length;

        // Accept an optional leading '.' for familiarity with jq/yq.
        if (raw[pos] == '.')
        {
            pos++;
            if (pos >= len)
            {
                return new ConfigSelector(raw, []);
            }
        }

        while (pos < len)
        {
            if (raw[pos] == '[')
            {
                segments.Add(ParseBracketSegment(raw, ref pos));
                if (pos < len && raw[pos] == '.')
                {
                    pos++;
                    if (pos >= len)
                    {
                        throw new ConfigUsageException($"Invalid selector '{raw}': trailing '.'.");
                    }
                }
                else if (pos < len && raw[pos] != '[')
                {
                    throw new ConfigUsageException($"Invalid selector '{raw}': expected '.' or '[' after ']' at position {pos}.");
                }
            }
            else
            {
                segments.Add(ParsePropertySegment(raw, ref pos));
                if (pos < len && raw[pos] == '.')
                {
                    pos++;
                    if (pos >= len)
                    {
                        throw new ConfigUsageException($"Invalid selector '{raw}': trailing '.'.");
                    }
                }
            }
        }

        return new ConfigSelector(raw, segments);
    }

    public bool TrySelect(JsonNode? root, out JsonNode? value)
    {
        var current = root;
        foreach (var segment in Segments)
        {
            if (segment.IsArrayIndex)
            {
                var idx = segment.ArrayIndex!.Value;
                if (current is not JsonArray arr || idx < 0 || idx >= arr.Count)
                {
                    value = null;
                    return false;
                }

                current = arr[idx];
            }
            else
            {
                var prop = segment.PropertyName!;
                if (current is not JsonObject obj || !obj.TryGetPropertyValue(prop, out current))
                {
                    value = null;
                    return false;
                }
            }
        }

        value = current;
        return true;
    }

    private static ConfigPathSegment ParsePropertySegment(string raw, ref int pos)
    {
        var start = pos;
        while (pos < raw.Length && raw[pos] is not '.' and not '[')
        {
            if (raw[pos] == ']' || char.IsWhiteSpace(raw[pos]))
            {
                throw new ConfigUsageException($"Invalid selector '{raw}': unexpected character '{raw[pos]}' at position {pos}.");
            }

            pos++;
        }

        if (pos == start)
        {
            throw new ConfigUsageException($"Invalid selector '{raw}': empty segment at position {pos}.");
        }

        return ConfigPathSegment.Property(raw[start..pos]);
    }

    private static ConfigPathSegment ParseBracketSegment(string raw, ref int pos)
    {
        pos++; // skip '['
        if (pos >= raw.Length)
        {
            throw new ConfigUsageException($"Invalid selector '{raw}': unclosed '['.");
        }

        if (raw[pos] is '"' or '\'')
        {
            var quote = raw[pos++];
            var sb = new StringBuilder();
            var closed = false;
            while (pos < raw.Length)
            {
                var ch = raw[pos++];
                if (ch == '\\')
                {
                    if (pos >= raw.Length)
                    {
                        throw new ConfigUsageException($"Invalid selector '{raw}': trailing escape inside quoted key.");
                    }

                    sb.Append(raw[pos++]);
                    continue;
                }

                if (ch == quote)
                {
                    closed = true;
                    break;
                }

                sb.Append(ch);
            }

            if (!closed)
            {
                throw new ConfigUsageException($"Invalid selector '{raw}': unclosed quoted key.");
            }

            if (pos >= raw.Length || raw[pos] != ']')
            {
                throw new ConfigUsageException($"Invalid selector '{raw}': expected ']' after quoted key at position {pos}.");
            }

            pos++; // skip ']'
            if (sb.Length == 0)
            {
                throw new ConfigUsageException($"Invalid selector '{raw}': empty quoted key.");
            }

            return ConfigPathSegment.Property(sb.ToString());
        }

        var start = pos;
        while (pos < raw.Length && raw[pos] != ']')
        {
            pos++;
        }

        if (pos >= raw.Length)
        {
            throw new ConfigUsageException($"Invalid selector '{raw}': unclosed '['.");
        }

        var indexText = raw[start..pos];
        pos++; // skip ']'

        if (indexText.Length == 0
            || indexText[0] is '+' or '-'
            || !int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            throw new ConfigUsageException($"Invalid selector '{raw}': invalid array index '[{indexText}]'.");
        }

        return ConfigPathSegment.Index(index);
    }
}
