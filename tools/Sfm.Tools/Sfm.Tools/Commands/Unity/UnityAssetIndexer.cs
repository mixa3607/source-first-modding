using System.Text.RegularExpressions;

namespace Sfm.Tools.Commands.Unity;

internal sealed record DummyShaderDedupPlan(
    Dictionary<string, string> GuidRemaps,
    List<string> DuplicateShaderFiles);

internal sealed partial class UnityAssetIndexer
{
    [GeneratedRegex(@"^\s*Shader\s+""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ShaderNameRegex();

    [GeneratedRegex(@"_\d+$")]
    private static partial Regex NumericSuffixRegex();

    public static string? TryReadShaderName(string shaderFilePath)
    {
        var text = File.ReadAllText(shaderFilePath);
        var m = ShaderNameRegex().Match(text);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static void IndexShaderFile(
        string filePath,
        List<string> excludedShaderDirs,
        Dictionary<string, string> shaderByName)
    {
        if (IsInsideAnyDir(filePath, excludedShaderDirs))
            return;

        var guid = UnityPackageTools.TryReadMetaGuid(filePath + ".meta");
        if (guid is null)
            return;

        var text = File.ReadAllText(filePath);
        if (text.Contains("DummyShader", StringComparison.Ordinal))
            return;

        var m = ShaderNameRegex().Match(text);
        if (m.Success)
            shaderByName.TryAdd(m.Groups[1].Value, guid);
    }

    public static void IndexComputeFile(string filePath, Dictionary<string, string> computeByStem)
    {
        var guid = UnityPackageTools.TryReadMetaGuid(filePath + ".meta");
        if (guid is null)
            return;

        var stem = Path.GetFileNameWithoutExtension(filePath);
        computeByStem.TryAdd(stem, guid);
    }

    public static Dictionary<string, string> BuildDummyShaderGuidMap(
        IReadOnlyList<string> dummyShaderDirs,
        Dictionary<string, string> shaderByName)
    {
        var shaderGuidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawDir in dummyShaderDirs)
        {
            var dir = Path.GetFullPath(rawDir);
            if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException($"Dummy shader directory not found: '{dir}'.");

            foreach (var shaderFile in Directory.EnumerateFiles(dir, "*.shader", SearchOption.AllDirectories))
            {
                var shaderName = TryReadShaderName(shaderFile);
                if (shaderName is null || !shaderByName.TryGetValue(shaderName, out var realGuid))
                    continue;

                if (UnityPackageTools.TryReadMetaGuid(shaderFile + ".meta") is { } oldGuid &&
                    !string.Equals(oldGuid, realGuid, StringComparison.Ordinal))
                {
                    shaderGuidMap[oldGuid] = realGuid;
                }
            }
        }

        return shaderGuidMap;
    }

    public static Dictionary<string, string> BuildDummyComputeGuidMap(
        IReadOnlyList<string> dummyComputeDirs,
        Dictionary<string, string> computeByStem)
    {
        var computeGuidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawDir in dummyComputeDirs)
        {
            var dir = Path.GetFullPath(rawDir);
            if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException($"Dummy compute directory not found: '{dir}'.");

            foreach (var assetFile in Directory.EnumerateFiles(dir, "*.asset", SearchOption.AllDirectories))
            {
                var stem = Path.GetFileNameWithoutExtension(assetFile);
                if (!computeByStem.TryGetValue(stem, out var realGuid))
                    continue;

                if (UnityPackageTools.TryReadMetaGuid(assetFile + ".meta") is { } oldGuid &&
                    !string.Equals(oldGuid, realGuid, StringComparison.Ordinal))
                {
                    computeGuidMap[oldGuid] = realGuid;
                }
            }
        }

        return computeGuidMap;
    }

    public static DummyShaderDedupPlan BuildDummyShaderDedupPlan(string projectDir, string assetsDir)
    {
        var byName = new Dictionary<string, List<(string FullPath, string RelPath, string Guid)>>(StringComparer.Ordinal);

        foreach (var shaderFile in Directory.EnumerateFiles(assetsDir, "*.shader", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var text = File.ReadAllText(shaderFile);
            if (!text.Contains("DummyShader", StringComparison.Ordinal))
                continue;

            var m = ShaderNameRegex().Match(text);
            if (!m.Success)
                continue;

            var guid = UnityPackageTools.TryReadMetaGuid(shaderFile + ".meta");
            if (guid is null)
                continue;

            var relPath = UnityProjectPaths.NormalizeRelativePath(Path.GetRelativePath(projectDir, shaderFile));
            var name = m.Groups[1].Value;
            if (!byName.TryGetValue(name, out var list))
            {
                list = [];
                byName[name] = list;
            }

            list.Add((shaderFile, relPath, guid));
        }

        var guidRemaps = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicatesToDelete = new List<string>();

        foreach (var group in byName.Values)
        {
            if (group.Count <= 1)
                continue;

            var ordered = group
                .OrderBy(item => NumericSuffixRegex().IsMatch(Path.GetFileNameWithoutExtension(item.FullPath)) ? 1 : 0)
                .ThenBy(item => Path.GetFileName(item.FullPath).Length)
                .ThenBy(item => item.RelPath.Length)
                .ThenBy(item => item.RelPath, StringComparer.Ordinal)
                .ToList();

            var canonical = ordered[0];
            for (var i = 1; i < ordered.Count; i++)
            {
                var dup = ordered[i];
                if (!string.Equals(dup.Guid, canonical.Guid, StringComparison.Ordinal))
                    guidRemaps[dup.Guid] = canonical.Guid;
                duplicatesToDelete.Add(dup.FullPath);
            }
        }

        return new DummyShaderDedupPlan(guidRemaps, duplicatesToDelete);
    }

    public static string NormalizeDirPrefix(string dir)
    {
        var full = Path.GetFullPath(dir);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private static bool IsInsideAnyDir(string filePath, List<string> dirPrefixes)
    {
        if (dirPrefixes.Count == 0)
            return false;
        var full = Path.GetFullPath(filePath);
        foreach (var prefix in dirPrefixes)
        {
            if (full.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
