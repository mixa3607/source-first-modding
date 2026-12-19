namespace Sfm.Tools.Services.GameProfiles.Handlers;

internal readonly record struct BepInExConfigKey(string Section, string Key);

internal sealed class BepInExConfigDocument
{
    private static readonly char[] InvalidConfigChars = ['=', '\n', '\r', '\t', '\\', '"', '\'', '[', ']',];

    private readonly List<string> _lines;
    private readonly string _newline;
    private readonly Dictionary<BepInExConfigKey, (List<int> LineIndices, string Value)> _entries;
    private readonly Dictionary<string, int> _sectionInsertIndex;

    private BepInExConfigDocument(
        List<string> lines,
        string newline,
        Dictionary<BepInExConfigKey, (List<int> LineIndices, string Value)> entries,
        Dictionary<string, int> sectionInsertIndex)
    {
        _lines = lines;
        _newline = newline;
        _entries = entries;
        _sectionInsertIndex = sectionInsertIndex;
    }

    public static BepInExConfigDocument Empty() =>
        new([], "\r\n", new Dictionary<BepInExConfigKey, (List<int>, string)>(), new Dictionary<string, int>(StringComparer.Ordinal));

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

        var entries = new Dictionary<BepInExConfigKey, (List<int> LineIndices, string Value)>();
        var sectionInsertIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var currentSection = string.Empty;

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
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
                continue;
            }

            var key = trimmed[..eqIndex].Trim();
            var value = trimmed[(eqIndex + 1)..].Trim();
            var configKey = new BepInExConfigKey(currentSection, key);
            if (!entries.TryGetValue(configKey, out var existing))
            {
                existing = ([], value);
            }

            existing.LineIndices.Add(i);
            entries[configKey] = (existing.LineIndices, value);
            if (currentSection.Length > 0)
            {
                sectionInsertIndex[currentSection] = i + 1;
            }
        }

        return new BepInExConfigDocument(lines, newline, entries, sectionInsertIndex);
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
            if (!_entries.TryGetValue(key, out var current) || !string.Equals(current.Value, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public string Apply(IReadOnlyList<KeyValuePair<BepInExConfigKey, string>> desiredOrdered)
    {
        var result = new List<string>(_lines);
        var missingBySection = new List<(string Section, List<(string Key, string Value)> Items)>();
        var sectionIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (configKey, value) in desiredOrdered)
        {
            if (_entries.TryGetValue(configKey, out var existing))
            {
                var line = $"{configKey.Key} = {value}";
                foreach (var idx in existing.LineIndices)
                {
                    result[idx] = line;
                }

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
            if (_sectionInsertIndex.TryGetValue(section, out var insertIndex))
            {
                existingSectionInserts.Add((insertIndex, items.Select(item => $"{item.Key} = {item.Value}").ToList()));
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
