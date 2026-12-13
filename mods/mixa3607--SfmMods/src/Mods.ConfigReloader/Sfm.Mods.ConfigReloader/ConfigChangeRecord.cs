namespace Sfm.Mods.ConfigReloader;

internal readonly record struct ConfigChangeRecord(
    string SourceName,
    string Section,
    string Key,
    string OldValue,
    string NewValue)
{
    public string FormatDisplayLine()
    {
        return $"{SourceName} | [{Section}] {Key}: {FormatValue(OldValue)} -> {FormatValue(NewValue)}";
    }

    private static string FormatValue(string value)
    {
        const int maxLength = 36;
        if (string.IsNullOrEmpty(value))
            return "\"\"";

        return value.Length <= maxLength ? value : string.Concat(value.Substring(0, maxLength - 3), "...");
    }
}
