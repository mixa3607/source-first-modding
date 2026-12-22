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

        if (string.IsNullOrEmpty(projectRoot))
            return false;

        var psPath = Path.Combine(projectRoot, "ProjectSettings", "ProjectSettings.asset");
        if (!File.Exists(psPath))
            return false;

        try
        {
            foreach (var line in File.ReadLines(psPath))
            {
                var idx = line.IndexOf("m_ActiveColorSpace:", StringComparison.Ordinal);
                if (idx >= 0)
                    return line[(idx + "m_ActiveColorSpace:".Length)..].Trim() == "0";
            }
        }
        catch (IOException)
        {
        }

        return false;
    }

    public static string? ResolveLightmapEncoding(string? explicitEncoding, string? projectRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitEncoding))
            return explicitEncoding.Trim().ToLowerInvariant();

        if (string.IsNullOrEmpty(projectRoot))
            return null;

        var psPath = Path.Combine(projectRoot, "ProjectSettings", "ProjectSettings.asset");
        if (!File.Exists(psPath))
            return null;

        try
        {
            var inLmSection = false;
            var isStandalone = false;
            foreach (var raw in File.ReadLines(psPath))
            {
                var line = raw.Trim();
                if (line.StartsWith("m_BuildTargetGroupLightmapEncodingQuality:", StringComparison.Ordinal))
                {
                    inLmSection = true;
                    isStandalone = false;
                    continue;
                }

                if (!inLmSection)
                    continue;

                if (raw.Length > 2 && raw[2] != ' ' && raw[2] != '-')
                    break;

                if (line.StartsWith("- m_BuildTarget:", StringComparison.Ordinal) ||
                    line.StartsWith("m_BuildTarget:", StringComparison.Ordinal))
                {
                    isStandalone = line.Contains("Standalone", StringComparison.OrdinalIgnoreCase);
                }
                else if (isStandalone && line.StartsWith("m_EncodingQuality:", StringComparison.Ordinal))
                {
                    return line["m_EncodingQuality:".Length..].Trim() switch
                    {
                        "0" => "dldr",
                        "1" => "rgbm",
                        "2" => "hdr",
                        _ => null,
                    };
                }
            }
        }
        catch (IOException)
        {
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
