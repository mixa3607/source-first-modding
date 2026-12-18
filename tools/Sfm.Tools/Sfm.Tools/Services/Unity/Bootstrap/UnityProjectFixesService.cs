using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JetBrains.Annotations;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Unity.Bootstrap;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ManifestPatchResult(int Configured, int Updated, List<string> AddedMissing);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record AssetTreeScanResult(bool RgbmDetected, bool SpritesDetected, int OggMetasQualityFixed);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record RgbmLightmapPatchResult(bool RgbmDetected, bool Patched);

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
        bool dryRun,
        IReadOnlyDictionary<string, string>? ensureIfMissing = null);
    AssetTreeScanResult ScanAndFixAssetTree(string targetDir, bool dryRun, string? fallbackDir = null);
    RgbmLightmapPatchResult PatchProjectSettingsForRgbmLightmaps(
        string targetDir,
        bool dryRun,
        bool rgbmDetected,
        string? fallbackDir = null);
}

public sealed partial class UnityProjectFixesService : IUnityProjectFixesService
{
    public const string SpritePackageName = "com.unity.2d.sprite";
    public const string SpritePackageVersion = "1.0.0";
    private const int LightmapHeaderReadBytes = 65_536;
    private const string DefaultOggQuality = "0.75";

    private static readonly string[] LightmapCandidateSuffixes = [".texture2d", ".asset", ".exr.meta", ".png.meta"];
    private static readonly string[] TextureMetaSuffixes =
    [
        ".png.meta", ".jpg.meta", ".jpeg.meta", ".tga.meta", ".psd.meta",
        ".tif.meta", ".tiff.meta", ".bmp.meta", ".gif.meta", ".webp.meta",
        ".exr.meta", ".hdr.meta", ".dds.meta", ".ktx.meta", ".pvr.meta",
    ];

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"^[ \t]*m_LightmapFormat:[ \t]*2[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex RgbmLightmapRegex();

    [GeneratedRegex(@"^([ \t]*)m_BuildTargetGroupLightmapEncodingQuality:[ \t]*\[\][ \t]*(\r?)$", RegexOptions.Multiline)]
    private static partial Regex EmptyLightmapEncodingRegex();

    [GeneratedRegex(@"^AudioImporter:[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex AudioImporterRegex();

    [GeneratedRegex(@"^([ \t]+quality:[ \t]*)0[ \t]*(\r?)$", RegexOptions.Multiline)]
    private static partial Regex OggQualityZeroRegex();

    [GeneratedRegex(@"^TextureImporter:[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex TextureImporterRegex();

    [GeneratedRegex(@"^[ \t]+textureType:[ \t]*8[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex SpriteTextureTypeRegex();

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
        bool dryRun,
        IReadOnlyDictionary<string, string>? ensureIfMissing = null)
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

        var addedMissing = new List<string>();
        if (ensureIfMissing is not null)
        {
            foreach (var (pkg, version) in ensureIfMissing)
            {
                if (!deps.ContainsKey(pkg))
                {
                    deps[pkg] = version;
                    addedMissing.Add(pkg);
                    updated++;
                }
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

        return new ManifestPatchResult(packages.Count, updated, addedMissing);
    }

    public AssetTreeScanResult ScanAndFixAssetTree(string targetDir, bool dryRun, string? fallbackDir = null)
    {
        var targetAssetsDir = Path.Combine(targetDir, "Assets");
        var assetsDir = Directory.Exists(targetAssetsDir)
            ? targetAssetsDir
            : dryRun && !string.IsNullOrEmpty(fallbackDir)
                ? Path.Combine(fallbackDir, "Assets")
                : targetAssetsDir;

        if (!Directory.Exists(assetsDir))
            return new AssetTreeScanResult(false, false, 0);

        var rgbmDetected = false;
        var spritesDetected = false;
        var oggMetasQualityFixed = 0;

        foreach (var filePath in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
        {
            var lower = Path.GetFileName(filePath).ToLowerInvariant();
            if (lower.EndsWith(".ogg.meta", StringComparison.Ordinal))
            {
                var content = File.ReadAllText(filePath);
                if (AudioImporterRegex().IsMatch(content))
                {
                    var updated = OggQualityZeroRegex().Replace(
                        content,
                        m => $"{m.Groups[1].Value}{DefaultOggQuality}{m.Groups[2].Value}");
                    if (!string.Equals(updated, content, StringComparison.Ordinal))
                    {
                        if (!dryRun)
                            FileOps.WriteAllTextUtf8(filePath, updated);
                        oggMetasQualityFixed++;
                    }
                }

                continue;
            }

            var checkLightmap = !rgbmDetected && LightmapCandidateSuffixes.Any(s => lower.EndsWith(s, StringComparison.Ordinal));
            var checkSprite = !spritesDetected && TextureMetaSuffixes.Any(s => lower.EndsWith(s, StringComparison.Ordinal));
            if (checkSprite)
            {
                var rel = PathSafety.GetRelativeUnixPath(assetsDir, filePath);
                if (rel.StartsWith("Editor/", StringComparison.Ordinal) || rel.Contains("/Editor/", StringComparison.Ordinal))
                    checkSprite = false;
            }

            if (!checkLightmap && !checkSprite)
                continue;

            var text = checkSprite ? File.ReadAllText(filePath) : ReadHeadText(filePath);
            if (checkLightmap && RgbmLightmapRegex().IsMatch(text))
                rgbmDetected = true;
            if (checkSprite && TextureImporterRegex().IsMatch(text) && SpriteTextureTypeRegex().IsMatch(text))
                spritesDetected = true;
        }

        return new AssetTreeScanResult(rgbmDetected, spritesDetected, oggMetasQualityFixed);
    }

    public RgbmLightmapPatchResult PatchProjectSettingsForRgbmLightmaps(
        string targetDir,
        bool dryRun,
        bool rgbmDetected,
        string? fallbackDir = null)
    {
        if (!rgbmDetected)
            return new RgbmLightmapPatchResult(false, false);

        var targetSettingsPath = Path.Combine(targetDir, "ProjectSettings", "ProjectSettings.asset");
        var readPath = File.Exists(targetSettingsPath)
            ? targetSettingsPath
            : dryRun && !string.IsNullOrEmpty(fallbackDir)
                ? Path.Combine(fallbackDir, "ProjectSettings", "ProjectSettings.asset")
                : targetSettingsPath;

        if (!File.Exists(readPath))
            return new RgbmLightmapPatchResult(true, false);

        var content = File.ReadAllText(readPath);
        if (!EmptyLightmapEncodingRegex().IsMatch(content))
            return new RgbmLightmapPatchResult(true, false);

        var eol = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var updated = EmptyLightmapEncodingRegex().Replace(
            content,
            m =>
            {
                var indent = m.Groups[1].Value;
                var cr = m.Groups[2].Value;
                return $"{indent}m_BuildTargetGroupLightmapEncodingQuality:{eol}{indent}- m_BuildTarget: Standalone{eol}{indent}  m_EncodingQuality: 1{cr}";
            },
            1);

        if (!dryRun)
            FileOps.WriteAllTextUtf8(targetSettingsPath, updated);

        return new RgbmLightmapPatchResult(true, true);
    }

    private static void WriteMetaIfMissing(string assetPath, string seedPrefix, string projectRoot, Func<string, string> buildMeta)
    {
        var metaPath = $"{assetPath}.meta";
        if (File.Exists(metaPath)) return;
        var rel = PathSafety.GetRelativeUnixPath(projectRoot, assetPath);
        FileOps.WriteAllTextUtf8(metaPath, buildMeta(DeterministicGuid($"{seedPrefix}:{rel}")));
    }

    private static string ReadHeadText(string path)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[LightmapHeaderReadBytes];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }
}
