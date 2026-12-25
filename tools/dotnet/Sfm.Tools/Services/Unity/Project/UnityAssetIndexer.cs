using System.Text;
using System.Text.RegularExpressions;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Project;

public sealed record DummyAssetRemapPlan(
    Dictionary<string, string> GuidMap,
    List<string> RemappedFiles);

internal readonly record struct IndexedShaderTarget(string Guid, bool FromDummyDir, string FilePath);

internal sealed partial class UnityAssetIndexer
{
    [GeneratedRegex(@"^\s*Shader\s+""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ShaderNameRegex();

    [GeneratedRegex(@"\bProperties\s*\{", RegexOptions.Singleline)]
    private static partial Regex PropertiesBlockRegex();

    [GeneratedRegex(@"^\s*(?:\[[^\]]+\]\s*)*([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.Multiline)]
    private static partial Regex PropertyDeclRegex();

    [GeneratedRegex(@"^---[ \t]+!u!72[ \t]+&", RegexOptions.Multiline)]
    private static partial Regex ComputeAssetHeaderRegex();

    [GeneratedRegex(@"^---[ \t]+!u!(-?\d+)[ \t]+&", RegexOptions.Multiline)]
    private static partial Regex AnyUnityDocHeaderRegex();

    [GeneratedRegex(@"^\s+m_Name:\s*(.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex YamlNameRegex();

    public void IndexShaderFile(
        string filePath,
        IReadOnlyList<string> dummyShaderDirs,
        Dictionary<string, IndexedShaderTarget> shaderByName)
    {
        var guid = UnityMetaFileHelper.TryReadGuid(filePath + ".meta");
        if (guid is null)
            return;

        if (!TryInspectShader(filePath, out var shaderName, out var isDummy) || isDummy)
            return;

        var fromDummyDir = IsInsideAnyDir(filePath, dummyShaderDirs);
        if (!shaderByName.TryGetValue(shaderName, out var existing))
        {
            shaderByName[shaderName] = new IndexedShaderTarget(guid, fromDummyDir, filePath);
        }
        else if (existing.FromDummyDir && !fromDummyDir)
        {
            shaderByName[shaderName] = new IndexedShaderTarget(guid, false, filePath);
        }
    }

    public void IndexComputeFile(string filePath, Dictionary<string, string> computeByStem)
    {
        var guid = UnityMetaFileHelper.TryReadGuid(filePath + ".meta");
        if (guid is null)
            return;

        var stem = Path.GetFileNameWithoutExtension(filePath);
        computeByStem.TryAdd(stem, guid);
    }

    public DummyAssetRemapPlan BuildDummyShaderGuidMap(
        IReadOnlyList<string> dummyShaderDirs,
        IReadOnlyDictionary<string, IndexedShaderTarget> shaderByName)
    {
        var guidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var remappedFiles = new List<string>();
        var targetPropsCache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        HashSet<string> GetCachedPropSet(string path)
        {
            if (!targetPropsCache.TryGetValue(path, out var set))
            {
                set = new HashSet<string>(ExtractPropertyNames(File.ReadAllText(path)), StringComparer.Ordinal);
                targetPropsCache[path] = set;
            }

            return set;
        }

        foreach (var rawDir in dummyShaderDirs)
        {
            var dir = Path.GetFullPath(rawDir);
            if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException($"Dummy shader directory not found: '{dir}'.");

            foreach (var file in Directory.EnumerateFiles(dir, "*.shader", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                if (!TryInspectShader(file, out var shaderName, out var isDummy))
                    continue;
                if (!shaderByName.TryGetValue(shaderName, out var target))
                    continue;
                if (target.FromDummyDir && !isDummy)
                    continue;

                if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is not { } oldGuid ||
                    string.Equals(oldGuid, target.Guid, StringComparison.Ordinal))
                {
                    continue;
                }

                // Guard against remapping two distinct shaders that happen to share the same ShaderLab name
                // (e.g. two distinct shaders sharing the same ShaderLab name) by comparing their Properties { ... } name sets.
                var dummyProps = GetCachedPropSet(file);
                var targetProps = GetCachedPropSet(target.FilePath);
                if ((dummyProps.Count > 0 || targetProps.Count > 0) && !dummyProps.SetEquals(targetProps))
                    continue;

                guidMap[oldGuid] = target.Guid;
                remappedFiles.Add(file);
            }
        }

        return new DummyAssetRemapPlan(guidMap, remappedFiles);
    }

    public DummyAssetRemapPlan BuildDummyComputeGuidMap(
        IReadOnlyList<string> dummyComputeDirs,
        IReadOnlyDictionary<string, string> computeByStem,
        string? resourcesDir = null)
    {
        var guidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var remappedFiles = new List<string>();
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);

        void ScanDir(string dir, bool requireComputeHeader)
        {
            var fullDir = Path.GetFullPath(dir);
            if (!Directory.Exists(fullDir))
                return;

            foreach (var file in Directory.EnumerateFiles(fullDir, "*.asset", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                if (!seenFiles.Add(file))
                    continue;

                if (requireComputeHeader)
                {
                    if (!TryInspectComputeAsset(file, out _))
                        continue;
                }
                else if (HasNonComputeUnityHeader(file))
                {
                    continue;
                }

                var stem = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrEmpty(stem))
                    continue;

                var siblingCompute = Path.Combine(Path.GetDirectoryName(file)!, $"{stem}.compute");
                var realGuid = File.Exists(siblingCompute)
                    ? UnityMetaFileHelper.TryReadGuid(siblingCompute + ".meta")
                    : null;
                if (realGuid is null && !computeByStem.TryGetValue(stem, out realGuid))
                    continue;

                if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is { } oldGuid &&
                    !string.Equals(oldGuid, realGuid, StringComparison.Ordinal))
                {
                    guidMap[oldGuid] = realGuid;
                    remappedFiles.Add(file);
                }
            }
        }

        foreach (var rawDir in dummyComputeDirs)
        {
            var dir = Path.GetFullPath(rawDir);
            if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException($"Dummy compute directory not found: '{dir}'.");
            ScanDir(dir, requireComputeHeader: false);
        }

        if (!string.IsNullOrWhiteSpace(resourcesDir) && Directory.Exists(resourcesDir))
            ScanDir(resourcesDir, requireComputeHeader: true);

        return new DummyAssetRemapPlan(guidMap, remappedFiles);
    }

    public static bool TryInspectComputeAsset(string filePath, out string computeName)
    {
        computeName = string.Empty;
        var header = ReadHeaderPrefix(filePath, 1024);
        if (string.IsNullOrEmpty(header) || !ComputeAssetHeaderRegex().IsMatch(header))
            return false;

        var nameMatch = YamlNameRegex().Match(header);
        if (nameMatch.Success)
        {
            var raw = nameMatch.Groups[1].Value.Trim().Trim('\'', '"');
            if (!string.IsNullOrEmpty(raw))
            {
                computeName = raw;
                return true;
            }
        }

        computeName = Path.GetFileNameWithoutExtension(filePath);
        return true;
    }

    public static List<string> ExtractPropertyNames(string shaderSource)
    {
        var stripped = StripComments(shaderSource);
        var propMatch = PropertiesBlockRegex().Match(stripped);
        if (!propMatch.Success)
            return [];

        var start = propMatch.Index + propMatch.Length;
        var depth = 1;
        var end = start;
        var inQuotes = false;
        while (end < stripped.Length && depth > 0)
        {
            var ch = stripped[end];
            if (ch == '"' && (end == 0 || stripped[end - 1] != '\\'))
                inQuotes = !inQuotes;
            else if (!inQuotes)
            {
                if (ch == '{') depth++;
                else if (ch == '}') depth--;
            }

            end++;
        }

        var block = stripped[start..Math.Max(start, end - 1)];
        var names = new List<string>();
        foreach (Match m in PropertyDeclRegex().Matches(block))
            names.Add(m.Groups[1].Value);
        return names;
    }

    public static bool IsDummyShaderSource(string text) =>
        text.Contains("DummyShader", StringComparison.Ordinal) ||
        text.Contains("Hidden/InternalErrorShader", StringComparison.Ordinal);

    public static bool TryInspectShader(string filePath, out string shaderName, out bool isDummy)
    {
        var text = File.ReadAllText(filePath);
        isDummy = IsDummyShaderSource(text);
        var match = ShaderNameRegex().Match(text);
        if (match.Success)
        {
            shaderName = match.Groups[1].Value;
            return true;
        }

        shaderName = string.Empty;
        return false;
    }

    private static bool HasNonComputeUnityHeader(string filePath)
    {
        var header = ReadHeaderPrefix(filePath, 512);
        if (string.IsNullOrEmpty(header))
            return false;

        var m = AnyUnityDocHeaderRegex().Match(header);
        return m.Success && m.Groups[1].Value != "72";
    }

    private static string ReadHeaderPrefix(string filePath, int maxBytes)
    {
        if (!File.Exists(filePath))
            return string.Empty;

        using var fs = File.OpenRead(filePath);
        var buf = new byte[Math.Min(maxBytes, (int)Math.Min(fs.Length, maxBytes))];
        var read = fs.Read(buf, 0, buf.Length);
        if (read <= 0)
            return string.Empty;

        var offset = read >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(buf, offset, read - offset);
    }

    private static string StripComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        var i = 0;
        var inQuotes = false;
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch == '"' && (i == 0 || text[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
                sb.Append(ch);
                i++;
                continue;
            }

            if (!inQuotes && ch == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    i += 2;
                    while (i < text.Length && text[i] != '\n')
                        i++;
                    continue;
                }

                if (text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                    {
                        if (text[i] == '\n')
                            sb.Append('\n');
                        i++;
                    }

                    i = Math.Min(text.Length, i + 2);
                    continue;
                }
            }

            sb.Append(ch);
            i++;
        }

        return sb.ToString();
    }

    private static bool IsInsideAnyDir(string filePath, IReadOnlyList<string> dirs)
    {
        if (dirs.Count == 0)
            return false;

        foreach (var dir in dirs)
        {
            if (PathSafety.IsWithinRoot(dir, filePath))
                return true;
        }

        return false;
    }
}
