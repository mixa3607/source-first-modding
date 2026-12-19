using AssetRipper.Assets;
using AssetRipper.Export.UnityProjects;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Addressables;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal sealed class AddressablesGuidMap
{
    private const string BundledAssetProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider";
    private const string SceneProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.SceneProvider";

    private readonly Dictionary<string, UnityGuid> _byExactPath = new(StringComparer.Ordinal);

    public static AddressablesGuidMap? LoadFromInputs(IReadOnlyList<string> inputs, ILogger logger)
    {
        var catalogFiles = DiscoverCatalogFiles(inputs);
        if (catalogFiles.Count == 0)
            return null;

        var reader = new AddressablesCatalogReader();
        var map = new AddressablesGuidMap();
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
            IndexCatalog(catalog, map._byExactPath);
        }

        if (map._byExactPath.Count == 0)
            return null;

        logger.LogInformation(
            "Loaded {Count} original asset GUID(s) from {Catalogs} Addressables catalog(s)",
            map._byExactPath.Count,
            loadedCatalogs);

        return map;
    }

    public bool HasEntryForCollection(ExportCollection collection) =>
        TryFindByOriginalPath(collection, out _);

    public bool TryClaimScene(string relUnityPath, HashSet<UnityGuid> claimedGuids, out UnityGuid guid)
    {
        var normalized = NormalizePath(relUnityPath);
        if (_byExactPath.TryGetValue(normalized, out guid) && claimedGuids.Add(guid))
            return true;

        guid = default;
        return false;
    }

    public bool TryClaimByOriginalPath(ExportCollection collection, HashSet<UnityGuid> claimedCatalogGuids, out UnityGuid guid)
    {
        if (TryFindByOriginalPath(collection, out guid) && claimedCatalogGuids.Add(guid))
            return true;

        guid = default;
        return false;
    }

    private bool TryFindByOriginalPath(ExportCollection collection, out UnityGuid guid)
    {
        if (collection.PrimaryAsset is { } primary && TryFindAssetOriginalPath(primary, out guid))
            return true;

        foreach (var asset in collection.Assets)
        {
            if (TryFindAssetOriginalPath(asset, out guid))
                return true;
        }

        guid = default;
        return false;
    }

    private bool TryFindAssetOriginalPath(IUnityObjectBase asset, out UnityGuid guid)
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
        Dictionary<string, UnityGuid> byExactPath)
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

            if (!string.Equals(provider, BundledAssetProviderId, StringComparison.Ordinal) &&
                !string.Equals(provider, SceneProviderId, StringComparison.Ordinal))
            {
                continue;
            }

            var baseId = StripSubAsset(catalog.InternalIds[entry.InternalIdIndex]);
            if (!baseId.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                continue;

            var normalizedPath = NormalizePath(baseId);
            UnityGuid parsedGuid = default;
            var hasGuid = false;
            foreach (var key in keys)
            {
                if (key is not string rawKey)
                    continue;

                var hex = StripSubAsset(rawKey);
                if (GuidHex.IsValid(hex.AsSpan()))
                {
                    parsedGuid = UnityGuid.Parse(hex);
                    hasGuid = !parsedGuid.IsZero;
                    if (hasGuid)
                        break;
                }
            }

            if (!hasGuid)
                continue;

            byExactPath.TryAdd(normalizedPath, parsedGuid);

            var sanitizedPath = NormalizePath(FileSystem.FixInvalidPathCharacters(normalizedPath));
            if (!sanitizedPath.Equals(normalizedPath, StringComparison.Ordinal))
                byExactPath.TryAdd(sanitizedPath, parsedGuid);
        }
    }

    private static string StripSubAsset(string internalId)
    {
        var bracket = internalId.LastIndexOf('[');
        return bracket > 0 && internalId.EndsWith(']') ? internalId[..bracket] : internalId;
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().Trim('/').ToLowerInvariant();
}
