using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using JetBrains.Annotations;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Unity.Bootstrap;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ManifestPatchResult(int Configured, int Updated);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShadowedResourceWarning(string ResourcePath, string AssetPath, string PackagePath);

public sealed class UnityProjectFixesService
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string DeterministicGuid(string seed) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)).AsSpan(0, 16));

    public bool WriteFolderMetaIfMissing(string projectRoot, string dirPath, ISet<string>? reservedGuids = null)
    {
        var metaPath = $"{dirPath}.meta";
        if (File.Exists(metaPath) ||
            !PathSafety.TryGetRelativeUnixPath(projectRoot, dirPath, out var rel) ||
            !rel.StartsWith("Assets/", StringComparison.Ordinal))
        {
            return false;
        }

        var guid = DeterministicGuid($"sfm-folder:{rel}");
        if (reservedGuids is not null)
        {
            var attempt = 0;
            while (!reservedGuids.Add(guid))
            {
                attempt++;
                guid = DeterministicGuid($"sfm-folder:{rel}:{attempt}");
            }
        }

        FileOps.WriteAllTextUtf8(metaPath, $$"""
            fileFormatVersion: 2
            guid: {{guid}}
            folderAsset: yes
            DefaultImporter:
              externalObjects: {}
              userData: 
              assetBundleName: 
              assetBundleVariant: 
            """ + "\n");
        return true;
    }

    public void EnsureFolderMetaTree(string rootDir, string leafDir)
    {
        if (!PathSafety.TryGetRelativeUnixPath(rootDir, leafDir, out var rel))
            return;

        var cur = PathSafety.NormalizeDirectoryPath(rootDir);
        foreach (var part in rel.Split('/'))
        {
            cur = Path.Combine(cur, part);
            WriteFolderMetaIfMissing(rootDir, cur);
        }
    }

    public void WriteCsMetaIfMissing(string projectRoot, string csPath) =>
        WriteMetaIfMissing(csPath, "sfm-cs", projectRoot, guid => $$"""
            fileFormatVersion: 2
            guid: {{guid}}
            MonoImporter:
              externalObjects: {}
              serializedVersion: 2
              defaultReferences: []
              executionOrder: 0
              icon: {instanceID: 0}
              userData: 
              assetBundleName: 
              assetBundleVariant: 
            """ + "\n");

    public void WriteAsmdefMetaIfMissing(string projectRoot, string asmdefPath) =>
        WriteMetaIfMissing(asmdefPath, "sfm-asmdef", projectRoot, guid => $$"""
            fileFormatVersion: 2
            guid: {{guid}}
            AssemblyDefinitionImporter:
              externalObjects: {}
              userData: 
              assetBundleName: 
              assetBundleVariant: 
            """ + "\n");

    public bool RemovePluginAndMeta(string targetDir, string relDll, bool dryRun)
    {
        var fullDll = Path.Combine(targetDir, relDll.Replace('/', Path.DirectorySeparatorChar));
        var removed = false;
        foreach (var path in (string[])[fullDll, $"{fullDll}.meta"])
        {
            if (File.Exists(path))
            {
                if (!dryRun) File.Delete(path);
                removed = true;
            }
        }

        return removed;
    }

    public ManifestPatchResult PatchManifestJson(
        string targetDir,
        string fallbackManifestDir,
        IReadOnlyDictionary<string, string> packages,
        bool dryRun)
    {
        var manifestPath = Path.Combine(targetDir, "Packages", "manifest.json");
        var targetExists = File.Exists(manifestPath);
        var readPath = targetExists
            ? manifestPath
            : Path.Combine(fallbackManifestDir, "Packages", "manifest.json");

        var root = JsonNode.Parse(File.ReadAllText(readPath)) as JsonObject
                   ?? throw new InvalidDataException($"Packages/manifest.json must be a JSON object: '{readPath}'.");

        var deps = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetPropertyValue("dependencies", out var depsNode) && depsNode is JsonObject depsObj)
        {
            foreach (var (key, val) in depsObj)
            {
                if (val is JsonValue jv && jv.TryGetValue<string>(out var str))
                    deps[key] = str;
            }
        }

        var updated = 0;
        foreach (var (pkg, version) in packages)
        {
            if (!deps.TryGetValue(pkg, out var current) || !string.Equals(current, version, StringComparison.Ordinal))
            {
                deps[pkg] = version;
                updated++;
            }
        }

        if (!dryRun && (updated > 0 || !targetExists))
        {
            var sortedDeps = new JsonObject();
            foreach (var (pkg, version) in deps.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                sortedDeps[pkg] = JsonValue.Create(version);
            root["dependencies"] = sortedDeps;
            FileOps.WriteAllTextUtf8(manifestPath, root.ToJsonString(ManifestJsonOptions) + "\n");
        }

        return new ManifestPatchResult(packages.Count, updated);
    }

    public List<ShadowedResourceWarning> FindShadowedResources(string projectDir)
    {
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            return [];

        var assetResources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, relPath) in EnumerateRuntimeResources(projectDir, assetsDir, skipTestsDir: false))
        {
            if (!assetResources.TryGetValue(key, out var list))
            {
                list = [];
                assetResources[key] = list;
            }

            list.Add(relPath);
        }

        if (assetResources.Count == 0)
            return [];

        var warnings = new List<ShadowedResourceWarning>();
        var packageRoots = new List<string>();
        foreach (var parent in (string[])[Path.Combine(projectDir, "Library", "PackageCache"), Path.Combine(projectDir, "Packages")])
        {
            if (Directory.Exists(parent))
                packageRoots.AddRange(Directory.EnumerateDirectories(parent));
        }

        foreach (var pkgRoot in packageRoots)
        {
            foreach (var (key, pkgRel) in EnumerateRuntimeResources(projectDir, pkgRoot, skipTestsDir: true))
            {
                if (!assetResources.TryGetValue(key, out var assetPaths))
                    continue;

                foreach (var assetRel in assetPaths)
                    warnings.Add(new ShadowedResourceWarning(key, assetRel, pkgRel));
            }
        }

        warnings.Sort(static (a, b) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ResourcePath, b.ResourcePath);
            if (cmp != 0) return cmp;
            cmp = StringComparer.Ordinal.Compare(a.AssetPath, b.AssetPath);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.PackagePath, b.PackagePath);
        });
        return warnings;
    }

    private static IEnumerable<(string ResourceKey, string ProjectRelativePath)> EnumerateRuntimeResources(
        string projectRoot,
        string scanRoot,
        bool skipTestsDir)
    {
        var pending = new Stack<string>();
        pending.Push(scanRoot);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (IsIgnoredUnityFolder(name)
                    || string.Equals(name, "Editor", StringComparison.OrdinalIgnoreCase)
                    || (skipTestsDir && string.Equals(name, "Tests", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (string.Equals(name, "Resources", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var file in EnumerateResourceFiles(sub))
                    {
                        var relUnderRes = PathSafety.GetRelativeUnixPath(sub, file);
                        var ext = Path.GetExtension(relUnderRes);
                        var key = string.IsNullOrEmpty(ext) ? relUnderRes : relUnderRes[..^ext.Length];
                        yield return (key, PathSafety.GetRelativeUnixPath(projectRoot, file));
                    }

                    continue;
                }

                pending.Push(sub);
            }
        }
    }

    private static IEnumerable<string> EnumerateResourceFiles(string resourcesRoot)
    {
        var pending = new Stack<string>();
        pending.Push(resourcesRoot);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith('.')
                    || name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return file;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (!IsIgnoredUnityFolder(Path.GetFileName(sub)))
                    pending.Push(sub);
            }
        }
    }

    private static bool IsIgnoredUnityFolder(string name) =>
        string.IsNullOrEmpty(name) || name.StartsWith('.') || name.EndsWith('~');

    private static void WriteMetaIfMissing(string assetPath, string seedPrefix, string projectRoot, Func<string, string> buildMeta)
    {
        var metaPath = $"{assetPath}.meta";
        if (File.Exists(metaPath)) return;
        var rel = PathSafety.GetRelativeUnixPath(projectRoot, assetPath);
        FileOps.WriteAllTextUtf8(metaPath, buildMeta(DeterministicGuid($"{seedPrefix}:{rel}")));
    }
}
