using AssetRipper.Assets;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Addressables;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

/// <summary>
/// Loads original Unity asset GUIDs from Addressables <c>StreamingAssets/aa/catalog*.json</c>
/// files discovered under the game input directories so exported Addressables assets and scenes
/// preserve their original developer GUIDs (keeping <c>m_AssetGUID</c> and Localization references
/// valid without post-export YAML remapping).
/// </summary>
internal sealed class AddressablesGuidMap
{
    private const string BundledAssetProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider";
    private const string SceneProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.SceneProvider";

    private static readonly string[] AudioSourceExtensions = [".wav", ".mp3", ".ogg", ".aiff", ".aif", ".flac"];

    private static readonly Dictionary<string, HashSet<string>> CompatibleSourceExtensionsByExportExt =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".ogg"] = new(StringComparer.OrdinalIgnoreCase) { ".wav", ".mp3", ".aiff", ".aif", ".flac", ".ogg" },
            [".wav"] = new(StringComparer.OrdinalIgnoreCase) { ".wav", ".mp3", ".aiff", ".aif", ".flac", ".ogg" },
            [".png"] = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".tga", ".psd", ".psb", ".tif", ".tiff", ".bmp", ".gif" },
            [".tga"] = new(StringComparer.OrdinalIgnoreCase) { ".tga", ".png", ".psd", ".tif", ".tiff" },
            [".exr"] = new(StringComparer.OrdinalIgnoreCase) { ".exr", ".hdr" },
            [".shader"] = new(StringComparer.OrdinalIgnoreCase) { ".shader", ".shadergraph", ".shadersubgraph" },
            [".asset"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ".asset", ".inputactions", ".lighting", ".pbs", ".playable", ".signal",
                ".terrainlayer", ".guiskin", ".fontsettings", ".preset", ".spriteatlas", ".spriteatlasv2",
            },
            [".prefab"] = new(StringComparer.OrdinalIgnoreCase) { ".prefab", ".fbx", ".obj", ".dae", ".blend", ".glb", ".gltf" },
            [".txt"] = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".json", ".xml", ".md", ".bytes", ".csv", ".yaml", ".yml", ".inputactions" },
            [".bytes"] = new(StringComparer.OrdinalIgnoreCase) { ".bytes", ".txt", ".json", ".bin" },
            [".ttf"] = new(StringComparer.OrdinalIgnoreCase) { ".ttf", ".otf" },
            [".otf"] = new(StringComparer.OrdinalIgnoreCase) { ".otf", ".ttf" },
        };

    private readonly Dictionary<string, UnityGuid> _byExactPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (UnityGuid Guid, string SourceExtension)> _byUniqueStem = new(StringComparer.Ordinal);
    private readonly HashSet<UnityGuid> _claimedGuids = [];

    public static AddressablesGuidMap? LoadFromInputs(IReadOnlyList<string> inputs, ILogger logger)
    {
        var catalogFiles = DiscoverCatalogFiles(inputs);
        if (catalogFiles.Count == 0)
            return null;

        var reader = new AddressablesCatalogReader();
        var map = new AddressablesGuidMap();
        var stemCandidates = new Dictionary<string, List<(UnityGuid Guid, string SourceExtension)>>(StringComparer.Ordinal);
        var loadedCatalogs = 0;

        foreach (var catalogPath in catalogFiles)
        {
            AddressablesCatalogData catalog;
            try
            {
                catalog = reader.Read(catalogPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Skipping unreadable Addressables catalog: {Path}", catalogPath);
                continue;
            }

            loadedCatalogs++;
            IndexCatalog(catalog, map._byExactPath, stemCandidates);
        }

        if (map._byExactPath.Count == 0)
            return null;

        foreach (var (stem, list) in stemCandidates)
        {
            if (list.Count == 1)
                map._byUniqueStem[stem] = list[0];
        }

        logger.LogInformation(
            "Loaded {Count} original asset GUID(s) from {Catalogs} Addressables catalog(s)",
            map._byExactPath.Count,
            loadedCatalogs);

        return map;
    }

    public bool HasEntryForAsset(IUnityObjectBase asset, string exportExtension)
    {
        if (TryFindByOriginalPath(asset, out _))
            return true;

        var dir = NormalizePath(FileSystem.FixInvalidPathCharacters(asset.GetBestDirectory()));
        var name = asset.GetBestName();
        name = FileSystem.RemoveCloneSuffixes(name);
        name = FileSystem.RemoveInstanceSuffixes(name).Trim();
        var stem = (string.IsNullOrEmpty(name) ? asset.ClassName : FileSystem.FixInvalidFileNameCharacters(name)).ToLowerInvariant();
        var ext = exportExtension.TrimStart('.').ToLowerInvariant();
        return TryFindByDiskPath($"{dir}/{stem}.{ext}", out _);
    }

    public bool TryClaimScene(string relUnityPath, out UnityGuid guid)
    {
        var normalized = NormalizePath(relUnityPath);
        if (_byExactPath.TryGetValue(normalized, out guid) && _claimedGuids.Add(guid))
            return true;

        guid = default;
        return false;
    }

    public bool TryClaimByOriginalPath(IUnityObjectBase asset, out UnityGuid guid)
    {
        if (TryFindByOriginalPath(asset, out guid) && _claimedGuids.Add(guid))
            return true;

        guid = default;
        return false;
    }

    public bool TryClaimByDiskPath(string diskGroupKey, out UnityGuid guid)
    {
        if (TryFindByDiskPath(diskGroupKey, out guid) && _claimedGuids.Add(guid))
            return true;

        guid = default;
        return false;
    }

    private bool TryFindByOriginalPath(IUnityObjectBase asset, out UnityGuid guid)
    {
        var originalPath = asset.OriginalPath;
        if (string.IsNullOrWhiteSpace(originalPath))
        {
            guid = default;
            return false;
        }

        var normalized = NormalizePath(originalPath);
        if (_byExactPath.TryGetValue(normalized, out guid))
            return true;

        if (!normalized.StartsWith("assets/", StringComparison.Ordinal) &&
            _byExactPath.TryGetValue($"assets/{normalized}", out guid))
        {
            return true;
        }

        var sanitized = NormalizePath(FileSystem.FixInvalidPathCharacters(originalPath));
        if (!sanitized.Equals(normalized, StringComparison.Ordinal))
        {
            if (_byExactPath.TryGetValue(sanitized, out guid))
                return true;

            if (!sanitized.StartsWith("assets/", StringComparison.Ordinal) &&
                _byExactPath.TryGetValue($"assets/{sanitized}", out guid))
            {
                return true;
            }
        }

        guid = default;
        return false;
    }

    private bool TryFindByDiskPath(string diskGroupKey, out UnityGuid guid)
    {
        var normalized = NormalizePath(diskGroupKey);
        if (_byExactPath.TryGetValue(normalized, out guid))
            return true;

        if (!normalized.StartsWith("assets/", StringComparison.Ordinal))
        {
            var withAssets = $"assets/{normalized}";
            if (_byExactPath.TryGetValue(withAssets, out guid))
                return true;
            normalized = withAssets;
        }

        var exportExt = Path.GetExtension(normalized);
        if (exportExt.Equals(".ogg", StringComparison.OrdinalIgnoreCase) ||
            exportExt.Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            var stem = normalized[..^exportExt.Length];
            foreach (var srcExt in AudioSourceExtensions)
            {
                if (_byExactPath.TryGetValue(stem + srcExt, out guid))
                    return true;
            }
        }

        if (!string.IsNullOrEmpty(exportExt) &&
            CompatibleSourceExtensionsByExportExt.TryGetValue(exportExt, out var allowedSources))
        {
            var stem = normalized[..^exportExt.Length];
            if (_byUniqueStem.TryGetValue(stem, out var candidate) &&
                allowedSources.Contains(candidate.SourceExtension))
            {
                guid = candidate.Guid;
                return true;
            }
        }

        guid = default;
        return false;
    }

    private static List<string> DiscoverCatalogFiles(IReadOnlyList<string> inputs)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawInput in inputs)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
                continue;

            var fullPath = Path.GetFullPath(rawInput);
            if (!Directory.Exists(fullPath))
                continue;

            AddCatalogsFromAaDir(Path.Combine(fullPath, "StreamingAssets", "aa"), results, seen);

            foreach (var subDir in Directory.EnumerateDirectories(fullPath, "*_Data", SearchOption.TopDirectoryOnly))
                AddCatalogsFromAaDir(Path.Combine(subDir, "StreamingAssets", "aa"), results, seen);
        }

        results.Sort(StringComparer.Ordinal);
        return results;
    }

    private static void AddCatalogsFromAaDir(string aaDir, List<string> results, HashSet<string> seen)
    {
        if (!Directory.Exists(aaDir))
            return;

        foreach (var file in Directory.EnumerateFiles(aaDir, "catalog*.json", SearchOption.TopDirectoryOnly))
        {
            var full = Path.GetFullPath(file);
            if (seen.Add(full))
                results.Add(full);
        }
    }

    private static void IndexCatalog(
        AddressablesCatalogData catalog,
        Dictionary<string, UnityGuid> byExactPath,
        Dictionary<string, List<(UnityGuid Guid, string SourceExtension)>> stemCandidates)
    {
        for (var idx = 0; idx < catalog.Entries.Count; idx++)
        {
            var entry = catalog.Entries[idx];
            if (entry.InternalIdIndex < 0 || entry.InternalIdIndex >= catalog.InternalIds.Length)
                continue;

            if (!catalog.KeysByEntryIndex.TryGetValue(idx, out var keys))
                continue;

            var provider = entry.ProviderIndex >= 0 && entry.ProviderIndex < catalog.ProviderIds.Length
                ? catalog.ProviderIds[entry.ProviderIndex]
                : string.Empty;

            var rawInternalId = catalog.InternalIds[entry.InternalIdIndex];
            var baseId = StripSubAsset(rawInternalId);
            string? normalizedPath;

            if (string.Equals(provider, BundledAssetProviderId, StringComparison.Ordinal) ||
                string.Equals(provider, SceneProviderId, StringComparison.Ordinal))
            {
                if (!baseId.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    continue;

                normalizedPath = NormalizePath(baseId);
            }
            else if (string.IsNullOrEmpty(provider))
            {
                if (string.IsNullOrWhiteSpace(baseId))
                    continue;

                var sceneRel = NormalizePath(baseId);
                if (!sceneRel.StartsWith("assets/", StringComparison.Ordinal))
                    sceneRel = $"assets/{sceneRel}";
                if (!sceneRel.EndsWith(".unity", StringComparison.Ordinal))
                    sceneRel += ".unity";

                normalizedPath = sceneRel;
            }
            else
            {
                continue;
            }

            UnityGuid parsedGuid = default;
            var hasGuid = false;
            foreach (var key in keys)
            {
                if (key is string hex && GuidHex.IsValid(hex.AsSpan()))
                {
                    parsedGuid = UnityGuid.Parse(hex);
                    hasGuid = !parsedGuid.IsZero;
                    if (hasGuid)
                        break;
                }
            }

            if (!hasGuid)
                continue;

            if (!byExactPath.TryAdd(normalizedPath, parsedGuid))
                continue;

            AddStemCandidate(normalizedPath, parsedGuid, stemCandidates);

            var sanitizedPath = NormalizePath(FileSystem.FixInvalidPathCharacters(normalizedPath));
            if (!sanitizedPath.Equals(normalizedPath, StringComparison.Ordinal) &&
                byExactPath.TryAdd(sanitizedPath, parsedGuid))
            {
                AddStemCandidate(sanitizedPath, parsedGuid, stemCandidates);
            }
        }
    }

    private static void AddStemCandidate(
        string normalizedPath,
        UnityGuid guid,
        Dictionary<string, List<(UnityGuid Guid, string SourceExtension)>> stemCandidates)
    {
        var ext = Path.GetExtension(normalizedPath);
        if (string.IsNullOrEmpty(ext))
            return;

        var stem = normalizedPath[..^ext.Length];
        if (!stemCandidates.TryGetValue(stem, out var list))
        {
            list = [];
            stemCandidates[stem] = list;
        }

        list.Add((guid, ext));
    }

    private static string StripSubAsset(string internalId)
    {
        var bracket = internalId.IndexOf('[');
        return bracket > 0 && internalId.EndsWith(']') ? internalId[..bracket] : internalId;
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().Trim('/').ToLowerInvariant();
}
