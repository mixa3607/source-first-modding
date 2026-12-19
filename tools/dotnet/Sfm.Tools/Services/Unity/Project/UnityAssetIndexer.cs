using System.Text.RegularExpressions;
using Sfm.Tools.Services.Unity.Yaml;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Unity.Project;

public interface IUnityAssetIndexer
{
    void IndexShaderFile(
        string filePath,
        IReadOnlyList<string> excludedShaderDirs,
        Dictionary<string, string> shaderByName);

    void IndexComputeFile(string filePath, Dictionary<string, string> computeByStem);

    Dictionary<string, string> BuildDummyShaderGuidMap(
        IReadOnlyList<string> dummyShaderDirs,
        Dictionary<string, string> shaderByName);

    Dictionary<string, string> BuildDummyComputeGuidMap(
        IReadOnlyList<string> dummyComputeDirs,
        Dictionary<string, string> computeByStem);
}

internal sealed partial class UnityAssetIndexer : IUnityAssetIndexer
{
    [GeneratedRegex(@"^\s*Shader\s+""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ShaderNameRegex();

    private static string? TryReadShaderName(string shaderFilePath) =>
        TryInspectShader(shaderFilePath, out var shaderName, out _) ? shaderName : null;

    public void IndexShaderFile(
        string filePath,
        IReadOnlyList<string> excludedShaderDirs,
        Dictionary<string, string> shaderByName)
    {
        if (IsInsideAnyDir(filePath, excludedShaderDirs))
            return;

        var guid = UnityMetaFileHelper.TryReadGuid(filePath + ".meta");
        if (guid is null)
            return;

        if (TryInspectShader(filePath, out var shaderName, out var isDummy) && !isDummy)
            shaderByName.TryAdd(shaderName, guid);
    }

    public void IndexComputeFile(string filePath, Dictionary<string, string> computeByStem)
    {
        var guid = UnityMetaFileHelper.TryReadGuid(filePath + ".meta");
        if (guid is null)
            return;

        var stem = Path.GetFileNameWithoutExtension(filePath);
        computeByStem.TryAdd(stem, guid);
    }

    public Dictionary<string, string> BuildDummyShaderGuidMap(
        IReadOnlyList<string> dummyShaderDirs,
        Dictionary<string, string> shaderByName) =>
        BuildDummyGuidMap(dummyShaderDirs, "shader", "*.shader", TryReadShaderName, shaderByName);

    public Dictionary<string, string> BuildDummyComputeGuidMap(
        IReadOnlyList<string> dummyComputeDirs,
        Dictionary<string, string> computeByStem) =>
        BuildDummyGuidMap(dummyComputeDirs, "compute", "*.asset", Path.GetFileNameWithoutExtension, computeByStem);

    private static Dictionary<string, string> BuildDummyGuidMap(
        IReadOnlyList<string> dummyDirs,
        string kindLabel,
        string pattern,
        Func<string, string?> keySelector,
        IReadOnlyDictionary<string, string> targetByKey)
    {
        var guidMap = new Dictionary<string, string>(StringComparer.Ordinal);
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
                }
            }
        }

        return guidMap;
    }

    private static bool TryInspectShader(string filePath, out string shaderName, out bool isDummy)
    {
        var text = File.ReadAllText(filePath);
        isDummy = text.Contains("DummyShader", StringComparison.Ordinal);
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
