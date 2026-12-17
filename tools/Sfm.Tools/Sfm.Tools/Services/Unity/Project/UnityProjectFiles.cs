using System.Text;

namespace Sfm.Tools.Services.Unity.Project;

public interface IUnityProjectFiles
{
    IReadOnlySet<string> AllYamlExtensions { get; }

    IReadOnlySet<string> SerializeRefExtensions { get; }

    List<string> EnumerateYamlFiles(string rootDir, IReadOnlySet<string> extensions);

    IEnumerable<string> EnumerateSourceAssets(string rootDir);

    bool IsSkippableNonScriptAsset(string fullPath);

    void WriteFileSafely(string projectDir, string fullPath, string content);

    void DeleteFileSafely(string projectDir, string fullPath);
}

internal sealed class UnityProjectFiles : IUnityProjectFiles
{
    private static readonly HashSet<string> SourceAssetExtensionSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".shader", ".compute",
    };

    private static readonly HashSet<string> AllYamlExtensionSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ".unity", ".prefab", ".asset", ".controller", ".mat", ".anim", ".overrideController", ".playable", ".signal",
        ".mixer", ".mask", ".flare", ".lighting", ".terrainlayer", ".rendertexture",
    };

    private static readonly HashSet<string> SerializeRefExtensionSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ".asset", ".prefab", ".unity",
    };

    public IReadOnlySet<string> AllYamlExtensions => AllYamlExtensionSet;

    public IReadOnlySet<string> SerializeRefExtensions => SerializeRefExtensionSet;

    public List<string> EnumerateYamlFiles(string rootDir, IReadOnlySet<string> extensions) =>
        FileOps.EnumerateFilesDeterministic(rootDir, extensions, skipDotDirs: true, skipBuildDirs: false);

    public IEnumerable<string> EnumerateSourceAssets(string rootDir) =>
        FileOps.EnumerateFilesDeterministic(rootDir, SourceAssetExtensionSet, skipDotDirs: true, skipBuildDirs: true);

    // Skip binary .asset blobs and heavy pure-geometry/baked Unity YAML assets
    // (Mesh, TerrainData, NavMeshData, OcclusionCullingData, LightProbes, LightingDataAsset).
    public bool IsSkippableNonScriptAsset(string fullPath)
    {
        if (!Path.GetExtension(fullPath).Equals(".asset", StringComparison.OrdinalIgnoreCase))
            return false;

        Span<byte> buf = stackalloc byte[256];
        int read;
        using (var fs = File.OpenRead(fullPath))
            read = fs.Read(buf);

        var span = buf[..read];
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        if (span.Length < 5)
            return true;

        var header = Encoding.ASCII.GetString(span);
        if (!header.StartsWith("%YAML", StringComparison.Ordinal))
            return true;

        return header.Contains("--- !u!43 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!156 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!238 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!258 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!363 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!1120 ", StringComparison.Ordinal);
    }

    public void WriteFileSafely(string projectDir, string fullPath, string content)
    {
        var relPath = PathSafety.NormalizeRelativePath(Path.GetRelativePath(projectDir, fullPath));
        PathSafety.ResolveWithin(projectDir, relPath);
        PathSafety.EnsureNoSymlinks(projectDir, fullPath);
        File.WriteAllText(fullPath, content, FileOps.Utf8NoBom);
    }

    public void DeleteFileSafely(string projectDir, string fullPath)
    {
        if (!File.Exists(fullPath) && !PathSafety.IsSymbolicLink(fullPath))
            return;
        var relPath = PathSafety.NormalizeRelativePath(Path.GetRelativePath(projectDir, fullPath));
        PathSafety.ResolveWithin(projectDir, relPath);
        PathSafety.EnsureNoSymlinks(projectDir, fullPath);
        File.Delete(fullPath);
    }
}
