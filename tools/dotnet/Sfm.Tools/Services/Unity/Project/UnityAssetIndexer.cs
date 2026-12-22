using System.Text.RegularExpressions;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Project;

public sealed record DummyAssetRemapPlan(
    Dictionary<string, string> GuidMap,
    List<string> RemappedFiles);

internal readonly record struct IndexedShaderTarget(string Guid, bool FromDummyDir);

internal sealed partial class UnityAssetIndexer
{
    [GeneratedRegex(@"^\s*Shader\s+""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ShaderNameRegex();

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
            shaderByName[shaderName] = new IndexedShaderTarget(guid, fromDummyDir);
        }
        else if (existing.FromDummyDir && !fromDummyDir)
        {
            shaderByName[shaderName] = new IndexedShaderTarget(guid, false);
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

                if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is { } oldGuid &&
                    !string.Equals(oldGuid, target.Guid, StringComparison.Ordinal))
                {
                    guidMap[oldGuid] = target.Guid;
                    remappedFiles.Add(file);
                }
            }
        }

        return new DummyAssetRemapPlan(guidMap, remappedFiles);
    }

    public DummyAssetRemapPlan BuildDummyComputeGuidMap(
        IReadOnlyList<string> dummyComputeDirs,
        Dictionary<string, string> computeByStem) =>
        BuildDummyGuidMap(dummyComputeDirs, "compute", "*.asset", Path.GetFileNameWithoutExtension, computeByStem);

    private static DummyAssetRemapPlan BuildDummyGuidMap(
        IReadOnlyList<string> dummyDirs,
        string kindLabel,
        string pattern,
        Func<string, string?> keySelector,
        IReadOnlyDictionary<string, string> targetByKey)
    {
        var guidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var remappedFiles = new List<string>();

        foreach (var rawDir in dummyDirs)
        {
            var dir = Path.GetFullPath(rawDir);
            if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException($"Dummy {kindLabel} directory not found: '{dir}'.");

            foreach (var file in Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                var key = keySelector(file);
                if (key is null || !targetByKey.TryGetValue(key, out var realGuid))
                    continue;

                if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is { } oldGuid &&
                    !string.Equals(oldGuid, realGuid, StringComparison.Ordinal))
                {
                    guidMap[oldGuid] = realGuid;
                    remappedFiles.Add(file);
                }
            }
        }

        return new DummyAssetRemapPlan(guidMap, remappedFiles);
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
