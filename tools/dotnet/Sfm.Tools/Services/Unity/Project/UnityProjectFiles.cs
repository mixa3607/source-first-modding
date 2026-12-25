using Sfm.Tools.Services.Unity.Yaml;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Unity.Project;

public readonly record struct YamlBatchStats(int FilesScanned, int FilesModified);

internal sealed class UnityProjectFiles
{
    private static readonly HashSet<string> SourceAssetExtensionSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".shader", ".compute",
    };

    private static readonly HashSet<string> AllYamlExtensionSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ".unity", ".prefab", ".asset", ".controller", ".mat", ".anim", ".overrideController", ".playable", ".signal",
        ".mixer", ".mask", ".flare", ".lighting", ".terrainlayer", ".rendertexture", ".spriteatlas", ".spriteatlasv2",
    };

    public IReadOnlySet<string> AllYamlExtensions => AllYamlExtensionSet;

    public (string ProjectDir, string AssetsDir) ResolveProjectDirs(string projectDir)
    {
        var fullProjectDir = Path.GetFullPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        return (fullProjectDir, assetsDir);
    }

    public IEnumerable<string> EnumerateSourceAssets(string rootDir) =>
        FileOps.EnumerateFilesDeterministic(
            rootDir, SourceAssetExtensionSet, skipDotDirs: true, skipBuildDirs: true, skipTildeDirs: true);

    public YamlBatchStats ProcessYamlFiles(
        IReadOnlyList<string> rootDirs,
        IReadOnlySet<string> extensions,
        bool dryRun,
        Action<string, UnityYamlFile> visitor)
    {
        var filesScanned = 0;
        var filesModified = 0;

        foreach (var rootDir in rootDirs)
        {
            if (!Directory.Exists(rootDir))
                continue;

            foreach (var fullPath in FileOps.EnumerateFilesDeterministic(
                         rootDir, extensions, skipDotDirs: true, skipBuildDirs: false, skipTildeDirs: true))
            {
                var isAsset = Path.GetExtension(fullPath).Equals(".asset", StringComparison.OrdinalIgnoreCase);
                Func<string, bool>? skipPredicate = isAsset ? IsSkippableNonScriptAssetHeader : null;

                if (!UnityYamlFile.TryLoad(fullPath, out var yaml, skipPredicate) || yaml is null)
                    continue;

                filesScanned++;
                visitor(fullPath, yaml);

                if (!yaml.IsModified)
                    continue;

                filesModified++;
                if (!dryRun)
                    WriteYamlSafely(fullPath, yaml);
            }
        }

        return new YamlBatchStats(filesScanned, filesModified);
    }

    internal static void WriteYamlSafely(string fullPath, UnityYamlFile yaml)
    {
        var content = yaml.ToYamlString();
        var encoding = yaml.HasBom ? FileOps.Utf8Bom : FileOps.Utf8NoBom;
        FileOps.WriteAtomic(fullPath, tmp => File.WriteAllText(tmp, content, encoding));
    }

    // Skip binary .asset blobs and heavy pure-geometry/baked Unity YAML assets
    // (Mesh, TerrainData, NavMeshData, OcclusionCullingData, LightProbes, LightingDataAsset).
    private static bool IsSkippableNonScriptAssetHeader(string header) =>
        !header.StartsWith("%YAML", StringComparison.Ordinal) ||
        header.Contains("--- !u!43 ", StringComparison.Ordinal) ||
        header.Contains("--- !u!156 ", StringComparison.Ordinal) ||
        header.Contains("--- !u!238 ", StringComparison.Ordinal) ||
        header.Contains("--- !u!258 ", StringComparison.Ordinal) ||
        header.Contains("--- !u!363 ", StringComparison.Ordinal) ||
        header.Contains("--- !u!1120 ", StringComparison.Ordinal);
}
