using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityAddressablesDecodeOptions(
    string CatalogPath,
    string ProjectDir,
    string OutManifestPath,
    bool RemapGuids,
    bool DryRun);

internal sealed record UnityAddressablesEntry(
    string Group,
    string AssetPath,
    string Address,
    List<string> Labels);

internal sealed record UnityAddressablesGroup(
    string Name,
    string BundleMode,
    int DistinctBundleCount);

internal sealed record UnityAddressablesManifest(
    string? LocalizationSettingsPath,
    List<UnityAddressablesEntry> Entries,
    List<UnityAddressablesGroup> Groups);

internal sealed record UnityAddressablesDecodeResult(
    string CatalogPath,
    string ProjectDir,
    string OutManifestPath,
    bool DryRun,
    bool RemapGuids,
    string? LocalizationSettingsPath,
    int CatalogEntries,
    int MatchedEntries,
    int AudioFallbackMatches,
    int UnmatchedEntries,
    int GuidRemapPairs,
    int YamlFilesModified,
    int YamlGuidsRemapped,
    List<string> UnmatchedSamples);

internal sealed partial class UnityAddressablesDecodeService(ILogger<UnityAddressablesDecodeService> logger)
{
    private const string BundledAssetProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider";
    private const string SceneProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.SceneProvider";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex GuidOnlyRegex();

    [GeneratedRegex(@"(?<prefix>(?:\b(?:m_AssetGUID|_guid|m_TableCollectionNameGuidString):\s*""?|\bm_TableCollectionName:\s*""?GUID:))(?<guid>[0-9a-f]{32})\b")]
    private static partial Regex AddressableGuidFieldRegex();

    private readonly ILogger<UnityAddressablesDecodeService> _logger = logger;

    public UnityAddressablesDecodeResult Decode(UnityAddressablesDecodeOptions options)
    {
        var catalogPath = Path.GetFullPath(options.CatalogPath);
        if (!File.Exists(catalogPath))
            throw new FileNotFoundException($"Addressables catalog.json not found: '{catalogPath}'.", catalogPath);

        var projectDir = Path.GetFullPath(options.ProjectDir);
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        var outManifestPath = Path.GetFullPath(options.OutManifestPath);
        var catalog = AddressablesCatalogReader.Read(catalogPath);
        var assetIndex = BuildAssetCaseInsensitiveIndex(projectDir, assetsDir);

        var entriesByAssetPath = new Dictionary<string, (string Group, string Address, bool FromSubAsset, SortedSet<string> Labels)>(
            StringComparer.Ordinal);
        var bundlesByGroup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var catalogToNewGuid = new Dictionary<string, string>(StringComparer.Ordinal);
        var unmatchedSamples = new List<string>();
        var seenUnmatched = new HashSet<string>(StringComparer.Ordinal);
        var audioFallbackMatches = 0;

        for (var idx = 0; idx < catalog.Entries.Count; idx++)
        {
            var entry = catalog.Entries[idx];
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
                    RecordGuidMapping(idx, sceneAssetPath, projectDir, catalog.KeysByEntryIndex, catalogToNewGuid);
                }

                continue;
            }

            if (!baseId.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                continue;

            var group = AddressablesCatalogReader.ResolveGroupName(entry.DependencyKeyIndex, catalog);
            var bundleId = AddressablesCatalogReader.ResolveBundleId(entry.DependencyKeyIndex, catalog);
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
                    if (GuidOnlyRegex().IsMatch(baseKey) ||
                        string.Equals(baseKey, acc.Address, StringComparison.Ordinal) ||
                        string.Equals(baseKey, basePrimaryKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    acc.Labels.Add(ks);
                }
            }

            RecordGuidMapping(idx, matchedAssetPath, projectDir, catalog.KeysByEntryIndex, catalogToNewGuid);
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

        if (!options.DryRun)
        {
            var outDir = Path.GetDirectoryName(outManifestPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);
            File.WriteAllText(outManifestPath, JsonSerializer.Serialize(manifest, ManifestJsonOptions),
                UnityYamlFileTools.Utf8NoBom);
        }

        var yamlFilesModified = 0;
        var yamlGuidsRemapped = 0;
        if (options.RemapGuids && catalogToNewGuid.Count > 0)
        {
            (yamlFilesModified, yamlGuidsRemapped) = RemapYamlGuidStrings(
                projectDir, assetsDir, catalogToNewGuid, options.DryRun);
        }

        _logger.LogInformation(
            "Unity decode-addressables ({Mode}): matched={Matched} (audioFallback={Audio}), unmatched={Unmatched}, guidPairs={Pairs}, yamlModified={Modified}, yamlGuidsRemapped={Remapped}",
            options.DryRun ? "dry-run" : "apply",
            manifestEntries.Count,
            audioFallbackMatches,
            seenUnmatched.Count,
            catalogToNewGuid.Count,
            yamlFilesModified,
            yamlGuidsRemapped);

        return new UnityAddressablesDecodeResult(
            CatalogPath: catalogPath,
            ProjectDir: projectDir,
            OutManifestPath: outManifestPath,
            DryRun: options.DryRun,
            RemapGuids: options.RemapGuids,
            LocalizationSettingsPath: locSettingsPath,
            CatalogEntries: catalog.Entries.Count,
            MatchedEntries: manifestEntries.Count,
            AudioFallbackMatches: audioFallbackMatches,
            UnmatchedEntries: seenUnmatched.Count,
            GuidRemapPairs: catalogToNewGuid.Count,
            YamlFilesModified: yamlFilesModified,
            YamlGuidsRemapped: yamlGuidsRemapped,
            UnmatchedSamples: unmatchedSamples);
    }

    private static (int FilesModified, int GuidsRemapped) RemapYamlGuidStrings(
        string projectDir,
        string assetsDir,
        Dictionary<string, string> catalogToNewGuid,
        bool dryRun)
    {
        var filesModified = 0;
        var guidsRemapped = 0;

        foreach (var fullPath in UnityYamlFileTools.EnumerateYamlFiles(assetsDir, UnityYamlFileTools.AllYamlExtensions))
        {
            if (UnityYamlFileTools.IsSkippableNonScriptAsset(fullPath))
                continue;

            var original = File.ReadAllText(fullPath, Encoding.UTF8);
            var changed = false;

            var updated = AddressableGuidFieldRegex().Replace(original, match =>
            {
                var oldGuid = match.Groups["guid"].Value;
                if (!catalogToNewGuid.TryGetValue(oldGuid, out var newGuid))
                    return match.Value;

                changed = true;
                guidsRemapped++;
                return match.Groups["prefix"].Value + newGuid;
            });

            if (!changed)
                continue;

            filesModified++;
            if (!dryRun)
                UnityYamlFileTools.WriteFileSafely(projectDir, fullPath, updated);
        }

        return (filesModified, guidsRemapped);
    }

    private static void RecordGuidMapping(
        int entryIndex,
        string matchedAssetPath,
        string projectDir,
        Dictionary<int, List<object>> entryKeys,
        Dictionary<string, string> catalogToNewGuid)
    {
        if (!entryKeys.TryGetValue(entryIndex, out var keys))
            return;

        var metaPath = Path.Combine(projectDir, matchedAssetPath.Replace('/', Path.DirectorySeparatorChar) + ".meta");
        var newGuid = UnityPackageTools.TryReadMetaGuid(metaPath);
        if (newGuid is null)
            return;

        foreach (var k in keys)
        {
            if (k is string oldGuid && GuidOnlyRegex().IsMatch(oldGuid) &&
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
            var rel = UnityProjectPaths.NormalizeRelativePath(Path.GetRelativePath(projectDir, file));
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
            : UnityProjectPaths.NormalizeRelativePath(Path.GetRelativePath(projectDir, found));
    }

    private static string StripSubAsset(string internalId)
    {
        var bracket = internalId.IndexOf('[');
        return bracket > 0 && internalId.EndsWith(']') ? internalId[..bracket] : internalId;
    }
}
