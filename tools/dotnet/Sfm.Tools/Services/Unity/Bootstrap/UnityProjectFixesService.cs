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

public interface IUnityProjectFixesService
{
    void EnsureFolderMetaTree(string rootDir, string leafDir);
    void WriteCsMetaIfMissing(string projectRoot, string csPath);
    void WriteAsmdefMetaIfMissing(string projectRoot, string asmdefPath);
    bool RemovePluginAndMeta(string targetDir, string relDll, bool dryRun);
    bool EnsureUrpProjectSettings(string targetDir, int materialVersion, bool dryRun);
    ManifestPatchResult PatchManifestJson(
        string targetDir,
        string fallbackManifestDir,
        IReadOnlyDictionary<string, string> packages,
        bool dryRun);
}

public sealed class UnityProjectFixesService : IUnityProjectFixesService
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string DeterministicGuid(string seed) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)).AsSpan(0, 16));

    public void EnsureFolderMetaTree(string rootDir, string leafDir)
    {
        if (!PathSafety.TryGetRelativeUnixPath(rootDir, leafDir, out var rel))
            return;

        var cur = PathSafety.NormalizeDirectoryPath(rootDir);
        var relCur = "";
        foreach (var part in rel.Split('/'))
        {
            cur = Path.Combine(cur, part);
            relCur = relCur.Length == 0 ? part : $"{relCur}/{part}";
            if (!relCur.StartsWith("Assets/", StringComparison.Ordinal))
                continue;

            var metaPath = $"{cur}.meta";
            if (File.Exists(metaPath))
                continue;

            var guid = DeterministicGuid($"sfm-folder:{relCur}");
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

    public bool EnsureUrpProjectSettings(string targetDir, int materialVersion, bool dryRun)
    {
        var settingsPath = Path.Combine(targetDir, "ProjectSettings", "URPProjectSettings.asset");
        if (File.Exists(settingsPath)) return false;
        if (!dryRun)
        {
            FileOps.WriteAllTextUtf8(settingsPath, $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!114 &1
                MonoBehaviour:
                  m_ObjectHideFlags: 61
                  m_CorrespondingSourceObject: {fileID: 0}
                  m_PrefabInstance: {fileID: 0}
                  m_PrefabAsset: {fileID: 0}
                  m_GameObject: {fileID: 0}
                  m_Enabled: 1
                  m_EditorHideFlags: 0
                  m_Script: {fileID: 11500000, guid: 247994e1f5a72c2419c26a37e9334c01, type: 3}
                  m_Name: 
                  m_EditorClassIdentifier: 
                  m_LastMaterialVersion: {{materialVersion}}
                """ + "\n");
        }

        return true;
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

    private static void WriteMetaIfMissing(string assetPath, string seedPrefix, string projectRoot, Func<string, string> buildMeta)
    {
        var metaPath = $"{assetPath}.meta";
        if (File.Exists(metaPath)) return;
        var rel = PathSafety.GetRelativeUnixPath(projectRoot, assetPath);
        FileOps.WriteAllTextUtf8(metaPath, buildMeta(DeterministicGuid($"{seedPrefix}:{rel}")));
    }
}
