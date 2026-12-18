using Sfm.Common.Services;
using Sfm.Common.Services.Addressables;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Addressables;

public interface IAddressablesCatalogResolver
{
    AddressablesCatalogResolution Resolve(
        AddressablesCatalogData catalog,
        string projectDir,
        string assetsDir);
}

internal sealed class AddressablesCatalogResolver : IAddressablesCatalogResolver
{
    private const string BundledAssetProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider";
    private const string SceneProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.SceneProvider";

    public AddressablesCatalogResolution Resolve(
        AddressablesCatalogData catalog,
        string projectDir,
        string assetsDir)
    {
        var assetIndex = BuildAssetCaseInsensitiveIndex(projectDir, assetsDir);

        var entriesByAssetPath = new Dictionary<string, (string Group, string Address, bool FromSubAsset, SortedSet<string> Labels)>(
            StringComparer.Ordinal);
        var bundlesByGroup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var catalogToNewGuid = new Dictionary<string, string>(StringComparer.Ordinal);
        var guidCache = new Dictionary<string, string?>(StringComparer.Ordinal);
        var unmatchedSamples = new List<string>();
        var seenUnmatched = new HashSet<string>(StringComparer.Ordinal);
        var audioFallbackMatches = 0;

        for (var idx = 0; idx < catalog.Entries.Count; idx++)
        {
            var entry = catalog.Entries[idx];
            if (entry.InternalIdIndex < 0 || entry.InternalIdIndex >= catalog.InternalIds.Length)
                continue;

            var provider = entry.ProviderIndex >= 0 && entry.ProviderIndex < catalog.ProviderIds.Length
                ? catalog.ProviderIds[entry.ProviderIndex]
                : "";
            var rawInternalId = catalog.InternalIds[entry.InternalIdIndex];
            var baseId = StripSubAsset(rawInternalId);
            var isSubAsset = !string.Equals(rawInternalId, baseId, StringComparison.Ordinal);

            // Non-bundled build-settings scenes (e.g. "Scenes/Initialization") can still carry an original GUID.
            var isBundledAssetOrScene =
                string.Equals(provider, BundledAssetProviderId, StringComparison.Ordinal) ||
                string.Equals(provider, SceneProviderId, StringComparison.Ordinal);
            if (!isBundledAssetOrScene)
            {
                if (string.IsNullOrEmpty(provider) &&
                    TryResolveAssetPath($"Assets/{baseId}.unity", assetIndex, out var sceneAssetPath, out _))
                {
                    RecordGuidMapping(idx, sceneAssetPath, projectDir, catalog.KeysByEntryIndex, catalogToNewGuid, guidCache);
                }

                continue;
            }

            if (!baseId.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                continue;

            var group = catalog.ResolveGroupName(entry.DependencyKeyIndex);
            var bundleId = catalog.ResolveBundleId(entry.DependencyKeyIndex);
            if (!string.IsNullOrEmpty(bundleId))
            {
                if (!bundlesByGroup.TryGetValue(group, out var bundles))
                {
                    bundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bundlesByGroup[group] = bundles;
                }

                bundles.Add(bundleId.Replace('\\', '/'));
            }

            if (!TryResolveAssetPath(baseId, assetIndex, out var matchedAssetPath, out var usedAudioFallback))
            {
                if (seenUnmatched.Add(baseId) && unmatchedSamples.Count < 50)
                    unmatchedSamples.Add(baseId);
                continue;
            }

            if (usedAudioFallback && !entriesByAssetPath.ContainsKey(matchedAssetPath))
                audioFallbackMatches++;

            var primaryKey = entry.PrimaryKeyIndex >= 0 && entry.PrimaryKeyIndex < catalog.Buckets.Count
                ? catalog.Buckets[entry.PrimaryKeyIndex].Key.ToString() ?? matchedAssetPath
                : matchedAssetPath;
            var basePrimaryKey = StripSubAsset(primaryKey);

            if (!entriesByAssetPath.TryGetValue(matchedAssetPath, out var acc))
            {
                acc = (group, isSubAsset ? basePrimaryKey : primaryKey, isSubAsset,
                    new SortedSet<string>(StringComparer.Ordinal));
                entriesByAssetPath[matchedAssetPath] = acc;
            }
            else if (acc.FromSubAsset && !isSubAsset)
            {
                acc = (acc.Group, primaryKey, false, acc.Labels);
                entriesByAssetPath[matchedAssetPath] = acc;
            }

            if (catalog.KeysByEntryIndex.TryGetValue(idx, out var keys))
            {
                foreach (var k in keys)
                {
                    if (k is not string ks)
                        continue;
                    if (string.Equals(ks, acc.Address, StringComparison.Ordinal) ||
                        string.Equals(ks, primaryKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var baseKey = StripSubAsset(ks);
                    if (UnityMetaFileHelper.IsValidGuid(baseKey) ||
                        string.Equals(baseKey, acc.Address, StringComparison.Ordinal) ||
                        string.Equals(baseKey, basePrimaryKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    acc.Labels.Add(ks);
                }
            }

            RecordGuidMapping(idx, matchedAssetPath, projectDir, catalog.KeysByEntryIndex, catalogToNewGuid, guidCache);
        }

        var manifestEntries = entriesByAssetPath
            .OrderBy(kv => kv.Value.Group, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new UnityAddressablesEntry(
                Group: kv.Value.Group,
                AssetPath: kv.Key,
                Address: kv.Value.Address,
                Labels: kv.Value.Labels.ToList()))
            .ToList();

        var manifestGroups = manifestEntries
            .Select(e => e.Group)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.Ordinal)
            .Select(groupName =>
            {
                var distinctBundles = bundlesByGroup.TryGetValue(groupName, out var bundles) ? bundles.Count : 0;
                var bundleMode = distinctBundles > 1 ? "PackSeparately" : "PackTogether";
                return new UnityAddressablesGroup(groupName, bundleMode, distinctBundles);
            })
            .ToList();

        var locSettingsPath = FindLocalizationSettingsPath(projectDir, assetsDir);
        var manifest = new UnityAddressablesManifest(locSettingsPath, manifestEntries, manifestGroups);

        return new AddressablesCatalogResolution(
            Manifest: manifest,
            CatalogToNewGuid: catalogToNewGuid,
            AudioFallbackMatches: audioFallbackMatches,
            UnmatchedEntries: seenUnmatched.Count,
            UnmatchedSamples: unmatchedSamples);
    }

    private static void RecordGuidMapping(
        int entryIndex,
        string matchedAssetPath,
        string projectDir,
        Dictionary<int, List<object>> entryKeys,
        Dictionary<string, string> catalogToNewGuid,
        Dictionary<string, string?> guidCache)
    {
        if (!entryKeys.TryGetValue(entryIndex, out var keys))
            return;

        if (!guidCache.TryGetValue(matchedAssetPath, out var newGuid))
        {
            var metaPath = Path.Combine(projectDir, matchedAssetPath.Replace('/', Path.DirectorySeparatorChar) + ".meta");
            newGuid = UnityMetaFileHelper.TryReadGuid(metaPath);
            guidCache[matchedAssetPath] = newGuid;
        }

        if (newGuid is null)
            return;

        foreach (var k in keys)
        {
            if (k is string oldGuid && UnityMetaFileHelper.IsValidGuid(oldGuid) &&
                !string.Equals(oldGuid, newGuid, StringComparison.Ordinal))
            {
                catalogToNewGuid[oldGuid] = newGuid;
            }
        }
    }

    private static Dictionary<string, string> BuildAssetCaseInsensitiveIndex(string projectDir, string assetsDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                continue;
            var rel = PathSafety.NormalizeRelativePath(Path.GetRelativePath(projectDir, file));
            map.TryAdd(rel, rel);
        }

        return map;
    }

    private static bool TryResolveAssetPath(
        string candidatePath,
        Dictionary<string, string> assetIndex,
        out string matchedPath,
        out bool usedAudioFallback)
    {
        var normalized = candidatePath.Replace('\\', '/');
        if (assetIndex.TryGetValue(normalized, out var exact))
        {
            matchedPath = exact;
            usedAudioFallback = false;
            return true;
        }

        var ext = Path.GetExtension(normalized);
        if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            var oggCandidate = normalized[..^ext.Length] + ".ogg";
            if (assetIndex.TryGetValue(oggCandidate, out var oggMatch))
            {
                matchedPath = oggMatch;
                usedAudioFallback = true;
                return true;
            }
        }

        matchedPath = "";
        usedAudioFallback = false;
        return false;
    }

    private static string? FindLocalizationSettingsPath(string projectDir, string assetsDir)
    {
        var found = Directory.EnumerateFiles(assetsDir, "LocalizationSettings.asset", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .FirstOrDefault();
        return found is null
            ? null
            : PathSafety.NormalizeRelativePath(Path.GetRelativePath(projectDir, found));
    }

    private static string StripSubAsset(string internalId)
    {
        var bracket = internalId.IndexOf('[');
        return bracket > 0 && internalId.EndsWith(']') ? internalId[..bracket] : internalId;
    }
}
