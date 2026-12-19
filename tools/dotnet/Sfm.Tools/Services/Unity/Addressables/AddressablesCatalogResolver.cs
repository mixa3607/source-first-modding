using Sfm.Common.Services;
using Sfm.Common.Services.Addressables;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Addressables;

internal sealed class AddressablesCatalogResolver
{
    public AddressablesCatalogResolution Resolve(
        AddressablesCatalogData catalog,
        string projectDir,
        string assetsDir)
    {
        var assetByGuid = BuildAssetGuidIndex(projectDir, assetsDir);

        var entriesByAssetPath = new Dictionary<string, (string Group, string Address, bool FromSubAsset, SortedSet<string> Labels)>(
            StringComparer.Ordinal);
        var bundlesByGroup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var unmatchedSamples = new List<string>();
        var seenUnmatched = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (idx, entry, rawInternalId, baseId) in catalog.EnumerateAssetEntries())
        {
            var isSubAsset = !string.Equals(rawInternalId, baseId, StringComparison.Ordinal);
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

            catalog.KeysByEntryIndex.TryGetValue(idx, out var keys);

            if (!TryResolveByGuid(keys, assetByGuid, out var matchedAssetPath))
            {
                if (seenUnmatched.Add(baseId) && unmatchedSamples.Count < 50)
                    unmatchedSamples.Add(baseId);
                continue;
            }

            var primaryKey = entry.PrimaryKeyIndex >= 0 && entry.PrimaryKeyIndex < catalog.Buckets.Count
                ? catalog.Buckets[entry.PrimaryKeyIndex].Key.ToString() ?? matchedAssetPath
                : matchedAssetPath;
            var basePrimaryKey = AddressablesCatalogData.StripSubAsset(primaryKey);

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

            if (keys is not null)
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

                    var baseKey = AddressablesCatalogData.StripSubAsset(ks);
                    if (AddressablesCatalogData.IsValidGuidHex(baseKey) ||
                        string.Equals(baseKey, acc.Address, StringComparison.Ordinal) ||
                        string.Equals(baseKey, basePrimaryKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    acc.Labels.Add(ks);
                }
            }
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
            UnmatchedEntries: seenUnmatched.Count,
            UnmatchedSamples: unmatchedSamples);
    }

    private static bool TryResolveByGuid(
        List<object>? keys,
        Dictionary<string, string> assetByGuid,
        out string matchedPath)
    {
        if (keys is not null)
        {
            foreach (var k in keys)
            {
                if (k is not string rawKey)
                    continue;

                var baseGuid = AddressablesCatalogData.StripSubAsset(rawKey);
                if (AddressablesCatalogData.IsValidGuidHex(baseGuid) &&
                    assetByGuid.TryGetValue(baseGuid.ToLowerInvariant(), out var found))
                {
                    matchedPath = found;
                    return true;
                }
            }
        }

        matchedPath = "";
        return false;
    }

    private static Dictionary<string, string> BuildAssetGuidIndex(
        string projectDir,
        string assetsDir)
    {
        var byGuid = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories)
                     .OrderBy(static p => p, StringComparer.Ordinal))
        {
            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                continue;

            if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is { } guid)
            {
                var rel = PathSafety.GetRelativeUnixPath(projectDir, file);
                byGuid.TryAdd(guid, rel);
            }
        }

        return byGuid;
    }

    private static string? FindLocalizationSettingsPath(string projectDir, string assetsDir)
    {
        var found = Directory.EnumerateFiles(assetsDir, "LocalizationSettings.asset", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .FirstOrDefault();
        return found is null
            ? null
            : PathSafety.GetRelativeUnixPath(projectDir, found);
    }
}
