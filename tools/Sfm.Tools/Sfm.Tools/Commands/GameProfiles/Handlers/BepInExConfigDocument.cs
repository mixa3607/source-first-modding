using System.Text;

namespace Sfm.Tools.Commands.GameProfiles.Handlers;

internal readonly record struct BepInExConfigKey(string Section, string Key);

internal sealed class BepInExConfigDocument
{
    public static readonly Encoding Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly char[] InvalidConfigChars = ['=', '\n', '\r', '\t', '\\', '"', '\'', '[', ']',];

    private readonly List<string> _lines;
    private readonly string _newline;
    private readonly Dictionary<BepInExConfigKey, string> _entries;

    private BepInExConfigDocument(
        List<string> lines,
        string newline,
        Dictionary<BepInExConfigKey, string> entries)
    {
        _lines = lines;
        _newline = newline;
        _entries = entries;
    }

    public static BepInExConfigDocument Empty() => new([], "\r\n", new Dictionary<BepInExConfigKey, string>());

    public static BepInExConfigDocument Parse(string content)
    {
        var newline = content.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : content.Contains('\n')
                ? "\n"
                : "\r\n";

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var entries = new Dictionary<BepInExConfigKey, string>();
        var currentSection = string.Empty;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2)
            {
                currentSection = trimmed[1..^1];
                continue;
            }

            var eqIndex = trimmed.IndexOf('=');
            if (eqIndex < 0)
            {
                continue;
            }

            var key = trimmed[..eqIndex].Trim();
            var value = trimmed[(eqIndex + 1)..].Trim();
            entries[new BepInExConfigKey(currentSection, key)] = value;
        }

        return new BepInExConfigDocument(lines, newline, entries);
    }

    public static void ValidateDefinition(string section, string key)
    {
        ValidatePart(section, "section");
        ValidatePart(key, "key");
    }

    public static void ValidateValue(string section, string key, string? value)
    {
        if (value is null)
        {
            throw new ArgumentException($"Config value for [{section}].{key} cannot be null.");
        }

        if (value.Contains('\r') || value.Contains('\n'))
        {
            throw new ArgumentException($"Config value for [{section}].{key} cannot contain line breaks.");
        }
    }

    public bool HasChanges(IReadOnlyDictionary<BepInExConfigKey, string> desired)
    {
        foreach (var (key, value) in desired)
        {
            if (!_entries.TryGetValue(key, out var current) || !string.Equals(current, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public string Apply(IReadOnlyList<KeyValuePair<BepInExConfigKey, string>> desiredOrdered)
    {
        var desiredLookup = new Dictionary<BepInExConfigKey, string>(desiredOrdered.Count);
        foreach (var (key, value) in desiredOrdered)
        {
            desiredLookup[key] = value;
        }

        var result = new List<string>(_lines);
        var updatedKeys = new HashSet<BepInExConfigKey>();
        var sectionInsertIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var currentSection = string.Empty;

        for (var i = 0; i < result.Count; i++)
        {
            var trimmed = result[i].Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                if (currentSection.Length > 0)
                {
                    sectionInsertIndex[currentSection] = i + 1;
                }

                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2)
            {
                currentSection = trimmed[1..^1];
                sectionInsertIndex[currentSection] = i + 1;
                continue;
            }

            var eqIndex = trimmed.IndexOf('=');
            if (eqIndex < 0)
            {
                if (currentSection.Length > 0)
                {
                    sectionInsertIndex[currentSection] = i + 1;
                }

                continue;
            }

            var key = trimmed[..eqIndex].Trim();
            var configKey = new BepInExConfigKey(currentSection, key);
            if (desiredLookup.TryGetValue(configKey, out var desiredValue))
            {
                result[i] = $"{key} = {desiredValue}";
                updatedKeys.Add(configKey);
            }

            if (currentSection.Length > 0)
            {
                sectionInsertIndex[currentSection] = i + 1;
            }
        }

        var missingBySection = new List<(string Section, List<(string Key, string Value)> Items)>();
        var sectionIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (configKey, value) in desiredOrdered)
        {
            if (updatedKeys.Contains(configKey))
            {
                continue;
            }

            if (!sectionIndexByName.TryGetValue(configKey.Section, out var listIndex))
            {
                listIndex = missingBySection.Count;
                sectionIndexByName[configKey.Section] = listIndex;
                missingBySection.Add((configKey.Section, []));
            }

            missingBySection[listIndex].Items.Add((configKey.Key, value));
        }

        var existingSectionInserts = new List<(int Index, List<string> Lines)>();
        var newSections = new List<(string Section, List<(string Key, string Value)> Items)>();

        foreach (var (section, items) in missingBySection)
        {
            if (sectionInsertIndex.TryGetValue(section, out var insertIndex))
            {
                var linesToInsert = items.Select(item => $"{item.Key} = {item.Value}").ToList();
                existingSectionInserts.Add((insertIndex, linesToInsert));
            }
            else
            {
                newSections.Add((section, items));
            }
        }

        foreach (var (index, linesToInsert) in existingSectionInserts.OrderByDescending(x => x.Index))
        {
            result.InsertRange(index, linesToInsert);
        }

        foreach (var (section, items) in newSections)
        {
            if (result.Count > 0 && !string.IsNullOrWhiteSpace(result[^1]))
            {
                result.Add(string.Empty);
            }

            result.Add($"[{section}]");
            foreach (var (key, value) in items)
            {
                result.Add($"{key} = {value}");
            }
        }

        return result.Count == 0 ? string.Empty : string.Join(_newline, result) + _newline;
    }

    private static void ValidatePart(string value, string partName)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException($"BepInEx config {partName} cannot be empty.");
        }

        if (value != value.Trim())
        {
            throw new ArgumentException($"BepInEx config {partName} cannot start or end with whitespace: '{value}'.");
        }

        if (value.IndexOfAny(InvalidConfigChars) >= 0)
        {
            throw new ArgumentException(
                $"BepInEx config {partName} '{value}' contains invalid characters (= \\n \\r \\t \\ \" ' [ ]).");
        }
    }
}
