using System.Text.RegularExpressions;

namespace Sfm.Tools.Services.Unity.Yaml;

public static partial class UnityMetaFileHelper
{
    [GeneratedRegex(@"^[0-9a-fA-F]{32}$")]
    private static partial Regex HexGuidRegex();

    public static bool IsValidGuid(string? value) =>
        value is not null && HexGuidRegex().IsMatch(value);

    public static string? TryReadGuid(string metaPath)
    {
        if (!File.Exists(metaPath))
            return null;

        using var reader = new StreamReader(metaPath);
        for (var i = 0; i < 16; i++)
        {
            var line = reader.ReadLine();
            if (line is null)
                return null;

            if (line.StartsWith("guid:", StringComparison.Ordinal))
            {
                var guid = line[5..].Trim();
                return IsValidGuid(guid) ? guid.ToLowerInvariant() : null;
            }
        }

        return null;
    }
}
