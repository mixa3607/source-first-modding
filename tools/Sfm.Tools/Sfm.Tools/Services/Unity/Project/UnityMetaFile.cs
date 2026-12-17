using System.Text.RegularExpressions;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Project;

public static partial class UnityMetaFile
{
    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex HexGuidRegex();

    public static bool IsValidGuid(string? value) =>
        value is not null && HexGuidRegex().IsMatch(value);

    public static string? TryReadGuid(string metaPath)
    {
        if (!File.Exists(metaPath))
            return null;

        try
        {
            if (!UnityYamlFile.TryLoad(metaPath, out var yaml) || yaml is null || yaml.Documents.Count == 0)
                return null;

            var guid = yaml.Documents[0].Root.GetString("guid");
            return IsValidGuid(guid) ? guid : null;
        }
        catch
        {
            return null;
        }
    }
}
