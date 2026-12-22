using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Sfm.ShaderVerifier.Validation;

public static class UnityProjectEnvironment
{
    public static string? FindEnclosingUnityProject(string fullFilePath)
    {
        var dir = Path.GetDirectoryName(fullFilePath);
        while (!string.IsNullOrEmpty(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "Assets")) &&
                (Directory.Exists(Path.Combine(dir, "ProjectSettings")) ||
                 Directory.Exists(Path.Combine(dir, "Packages"))))
            {
                return dir;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    public static bool ResolveGammaColorSpace(string? explicitColorSpace, string? projectRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitColorSpace))
            return explicitColorSpace.Trim().Equals("gamma", StringComparison.OrdinalIgnoreCase);

        var playerSettings = TryLoadPlayerSettings(projectRoot);
        if (playerSettings is null)
            return false;

        return TryGetScalar(playerSettings, "m_ActiveColorSpace") == "0";
    }

    public static string? ResolveLightmapEncoding(string? explicitEncoding, string? projectRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitEncoding))
            return explicitEncoding.Trim().ToLowerInvariant();

        var playerSettings = TryLoadPlayerSettings(projectRoot);
        if (playerSettings is null)
            return null;

        if (!playerSettings.Children.TryGetValue(
                new YamlScalarNode("m_BuildTargetGroupLightmapEncodingQuality"),
                out var listNode) ||
            listNode is not YamlSequenceNode seq)
        {
            return null;
        }

        foreach (var item in seq.Children)
        {
            if (item is not YamlMappingNode entry)
                continue;

            var target = TryGetScalar(entry, "m_BuildTarget");
            if (target is null || !target.Contains("Standalone", StringComparison.OrdinalIgnoreCase))
                continue;

            return TryGetScalar(entry, "m_EncodingQuality") switch
            {
                "0" => "dldr",
                "1" => "rgbm",
                "2" => "hdr",
                _ => null,
            };
        }

        return null;
    }

    public static Dictionary<string, string> CollectPackageRedirects(string? projectRoot, string unityDataDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(projectRoot))
        {
            ScanPackageDir(Path.Combine(projectRoot, "Packages"), stripAtVersion: false, map);
            ScanPackageDir(Path.Combine(projectRoot, "Library", "PackageCache"), stripAtVersion: true, map);
        }

        ScanPackageDir(Path.Combine(unityDataDir, "Resources", "PackageManager", "BuiltInPackages"), stripAtVersion: false, map);
        return map;
    }

    private static YamlMappingNode? TryLoadPlayerSettings(string? projectRoot)
    {
        if (string.IsNullOrEmpty(projectRoot))
            return null;

        var psPath = Path.Combine(projectRoot, "ProjectSettings", "ProjectSettings.asset");
        if (!File.Exists(psPath))
            return null;

        try
        {
            var yaml = new YamlStream();
            using var reader = new StreamReader(psPath);
            yaml.Load(reader);
            foreach (var doc in yaml.Documents)
            {
                if (doc.RootNode is YamlMappingNode root &&
                    root.Children.TryGetValue(new YamlScalarNode("PlayerSettings"), out var psNode) &&
                    psNode is YamlMappingNode playerSettings)
                {
                    return playerSettings;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (YamlException)
        {
        }

        return null;
    }

    private static string? TryGetScalar(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlScalarNode scalar
            ? scalar.Value?.Trim()
            : null;

    private static void ScanPackageDir(string dir, bool stripAtVersion, Dictionary<string, string> map)
    {
        if (!Directory.Exists(dir))
            return;

        try
        {
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name))
                    continue;

                var at = stripAtVersion ? name.IndexOf('@') : -1;
                var pkgName = at > 0 ? name[..at] : name;
                var key = "Packages/" + pkgName;
                map.TryAdd(key, sub.Replace('\\', '/'));
            }
        }
        catch (IOException)
        {
        }
    }
}
