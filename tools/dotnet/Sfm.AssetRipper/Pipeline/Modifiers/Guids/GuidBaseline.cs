using System.Text.RegularExpressions;
using AssetRipper.Primitives;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Addressables;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal sealed partial class GuidBaseline
{
    internal static readonly string[] TextureExtensions = ["png", "tga", "jpg", "jpeg", "exr", "bmp", "texture2d"];

    internal readonly record struct BaselineSlot(UnityGuid Guid, int SlotIndex);

    private readonly Dictionary<string, UnityGuid> _exactPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<UnityGuid>> _logicalGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<BaselineSlot>> _resourcesSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<UnityGuid, Dictionary<string, string>> _spriteIdsByTextureGuid = [];
    private readonly Dictionary<UnityGuid, string> _singleSpriteIdByTextureGuid = [];
    private readonly Dictionary<string, Dictionary<string, string>> _spriteIdsByTexturePath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _singleSpriteIdByTexturePath = new(StringComparer.Ordinal);
    private readonly HashSet<UnityGuid> _allGuids = [];
    private readonly HashSet<UnityGuid> _claimed;

    private GuidBaseline(HashSet<UnityGuid> claimed)
    {
        _claimed = claimed;
    }

    public static GuidBaseline Load(string unityProjectDir, ILogger logger, HashSet<UnityGuid> claimed)
    {
        var baseline = new GuidBaseline(claimed);
        var rootDir = PathSafety.NormalizeDirectoryPath(unityProjectDir);
        var assetsDir = Path.Combine(rootDir, "Assets");
        if (!Directory.Exists(assetsDir))
        {
            var exportedProjectDir = Path.Combine(rootDir, "ExportedProject");
            var exportedAssetsDir = Path.Combine(exportedProjectDir, "Assets");
            if (Directory.Exists(exportedAssetsDir))
            {
                rootDir = exportedProjectDir;
                assetsDir = exportedAssetsDir;
            }
            else
            {
                logger.LogWarning(
                    "GUID baseline directory '{Path}' does not contain an Assets/ (or ExportedProject/Assets/) folder; starting without baseline GUIDs",
                    rootDir);
                return baseline;
            }
        }

        foreach (var metaPath in Directory.EnumerateFiles(assetsDir, "*.meta", SearchOption.AllDirectories))
        {
            var relMeta = PathSafety.GetRelativeUnixPath(rootDir, metaPath);
            var relAssetLower = relMeta[..^".meta".Length].ToLowerInvariant();
            var parseSprites = IsTextureAssetPath(relAssetLower);
            if (!TryParseMetaFile(metaPath, parseSprites, out var guid, out var isFolder, out var spriteIds, out var singleSpriteId))
                continue;

            if (isFolder || guid.IsZero)
                continue;

            baseline.AddEntry(relAssetLower, guid, spriteIds, singleSpriteId);
        }

        foreach (var group in baseline._logicalGroups.Values)
            group.Sort(static (a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));

        foreach (var group in baseline._resourcesSlots.Values)
            group.Sort(static (a, b) => a.SlotIndex.CompareTo(b.SlotIndex));

        logger.LogInformation(
            "Loaded {Count} baseline asset GUID(s) from {Path}",
            baseline._exactPaths.Count,
            rootDir);

        return baseline;
    }

    public bool ContainsGuid(UnityGuid guid) => !guid.IsZero && _allGuids.Contains(guid);

    public int? TryFindResourcesSlotIndex(string normalizedGroupPath, UnityGuid guid)
    {
        if (!_resourcesSlots.TryGetValue(normalizedGroupPath, out var slots))
            return null;

        foreach (var slot in slots)
        {
            if (slot.Guid == guid)
                return slot.SlotIndex;
        }

        return null;
    }

    public bool TryClaimExactPath(string normalizedRelPath, out UnityGuid guid)
    {
        if (_exactPaths.TryGetValue(normalizedRelPath, out guid) && _claimed.Add(guid))
            return true;

        guid = default;
        return false;
    }

    public bool TryClaimLogicalGroup(string normalizedLogicalPath, out UnityGuid guid)
    {
        if (_logicalGroups.TryGetValue(normalizedLogicalPath, out var guids))
        {
            foreach (var candidate in guids)
            {
                if (_claimed.Add(candidate))
                {
                    guid = candidate;
                    return true;
                }
            }
        }

        guid = default;
        return false;
    }

    public IReadOnlyList<UnityGuid> GetUnclaimedLogicalGuids(string normalizedLogicalPath)
    {
        if (!_logicalGroups.TryGetValue(normalizedLogicalPath, out var guids))
            return [];

        var result = new List<UnityGuid>(guids.Count);
        foreach (var guid in guids)
        {
            if (!_claimed.Contains(guid))
                result.Add(guid);
        }

        return result;
    }

    public IReadOnlyList<BaselineSlot> GetUnclaimedResourcesSlots(string normalizedGroupPath)
    {
        if (!_resourcesSlots.TryGetValue(normalizedGroupPath, out var slots))
            return [];

        var result = new List<BaselineSlot>(slots.Count);
        foreach (var slot in slots)
        {
            if (!_claimed.Contains(slot.Guid))
                result.Add(slot);
        }

        return result;
    }

    public bool TryClaim(UnityGuid guid) => !guid.IsZero && _claimed.Add(guid);

    public bool TryGetSpriteId(UnityGuid textureGuid, string spriteName, out string spriteId)
    {
        if (!textureGuid.IsZero)
        {
            if (_spriteIdsByTextureGuid.TryGetValue(textureGuid, out var map) &&
                map.TryGetValue(spriteName, out spriteId!))
            {
                return true;
            }

            if (_singleSpriteIdByTextureGuid.TryGetValue(textureGuid, out spriteId!))
                return true;
        }

        spriteId = string.Empty;
        return false;
    }

    public bool TryGetSpriteId(string normalizedTexturePath, string spriteName, out string spriteId)
    {
        if (_spriteIdsByTexturePath.TryGetValue(normalizedTexturePath, out var map) &&
            map.TryGetValue(spriteName, out spriteId!))
        {
            return true;
        }

        if (_singleSpriteIdByTexturePath.TryGetValue(normalizedTexturePath, out spriteId!))
            return true;

        spriteId = string.Empty;
        return false;
    }

    private void AddEntry(
        string relAssetLower,
        UnityGuid guid,
        Dictionary<string, string>? spriteIds,
        string? singleSpriteId)
    {
        _allGuids.Add(guid);
        _exactPaths.TryAdd(relAssetLower, guid);

        var lastSlash = relAssetLower.LastIndexOf('/');
        var dir = lastSlash >= 0 ? relAssetLower[..lastSlash] : string.Empty;
        var fileName = lastSlash >= 0 ? relAssetLower[(lastSlash + 1)..] : relAssetLower;

        if (UnityResourcePathRules.IsUnderResources(dir))
        {
            AddLogicalGuid(relAssetLower, guid);
            AddResourcesSlot(relAssetLower, new BaselineSlot(guid, SlotIndex: -1));

            var dot = fileName.LastIndexOf('.');
            var stem = dot > 0 ? fileName[..dot] : fileName;
            var ext = dot > 0 ? fileName[dot..] : string.Empty;
            var match = NumericSuffixRegex().Match(stem);
            if (match.Success && int.TryParse(match.Groups[2].Value, out var slotIndex))
            {
                var baseStem = match.Groups[1].Value;
                var groupKey = string.IsNullOrEmpty(dir)
                    ? $"{baseStem}{ext}"
                    : $"{dir}/{baseStem}{ext}";
                AddLogicalGuid(groupKey, guid);
                AddResourcesSlot(groupKey, new BaselineSlot(guid, slotIndex));
            }
        }
        else if (AssetPathNaming.TryStripCollisionSubdirectory(dir, guid, out var parentDir))
        {
            var logicalKey = string.IsNullOrEmpty(parentDir)
                ? fileName
                : $"{parentDir}/{fileName}";
            AddLogicalGuid(logicalKey, guid);
        }
        else
        {
            AddLogicalGuid(relAssetLower, guid);

            var dot = fileName.LastIndexOf('.');
            var stem = dot > 0 ? fileName[..dot] : fileName;
            var ext = dot > 0 ? fileName[dot..] : string.Empty;
            var match = NumericSuffixRegex().Match(stem);
            if (match.Success && int.TryParse(match.Groups[2].Value, out _))
            {
                var baseStem = match.Groups[1].Value;
                var groupKey = string.IsNullOrEmpty(dir)
                    ? $"{baseStem}{ext}"
                    : $"{dir}/{baseStem}{ext}";
                AddLogicalGuid(groupKey, guid);
            }
        }

        if (spriteIds is { Count: > 0 })
        {
            _spriteIdsByTextureGuid[guid] = spriteIds;
            _spriteIdsByTexturePath[relAssetLower] = spriteIds;
        }
        else if (!string.IsNullOrEmpty(singleSpriteId))
        {
            _singleSpriteIdByTextureGuid[guid] = singleSpriteId;
            _singleSpriteIdByTexturePath[relAssetLower] = singleSpriteId;
        }
    }

    private void AddLogicalGuid(string logicalKey, UnityGuid guid)
    {
        if (!_logicalGroups.TryGetValue(logicalKey, out var list))
        {
            list = [];
            _logicalGroups[logicalKey] = list;
        }

        list.Add(guid);
    }

    private void AddResourcesSlot(string groupKey, BaselineSlot slot)
    {
        if (!_resourcesSlots.TryGetValue(groupKey, out var list))
        {
            list = [];
            _resourcesSlots[groupKey] = list;
        }

        list.Add(slot);
    }

    private static bool IsTextureAssetPath(string relAssetLower) =>
        TextureExtensions.Any(ext => relAssetLower.EndsWith($".{ext}", StringComparison.Ordinal));

    private static readonly YamlScalarNode KeyGuid = new("guid");
    private static readonly YamlScalarNode KeyFolderAsset = new("folderAsset");
    private static readonly YamlScalarNode KeySpriteSheet = new("spriteSheet");
    private static readonly YamlScalarNode KeySprites = new("sprites");
    private static readonly YamlScalarNode KeySpriteId = new("spriteID");
    private static readonly YamlScalarNode KeyName = new("name");

    private static bool TryParseMetaFile(
        string metaPath,
        bool parseSprites,
        out UnityGuid guid,
        out bool isFolder,
        out Dictionary<string, string>? spriteIds,
        out string? singleSpriteId)
    {
        guid = default;
        isFolder = false;
        spriteIds = null;
        singleSpriteId = null;

        if (!parseSprites)
            return TryParseMetaHeaderFast(metaPath, out guid, out isFolder);

        var stream = new YamlStream();
        try
        {
            using var reader = File.OpenText(metaPath);
            stream.Load(reader);
        }
        catch (YamlException)
        {
            return false;
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            return false;

        if (!TryGetScalar(root, KeyGuid, out var hex) || !AddressablesCatalogData.IsValidGuidHex(hex.AsSpan()))
            return false;

        guid = UnityGuid.Parse(hex);

        if (TryGetScalar(root, KeyFolderAsset, out var folderVal) &&
            (folderVal.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
             folderVal.Equals("true", StringComparison.OrdinalIgnoreCase)))
        {
            isFolder = true;
            return true;
        }

        foreach (var (_, importerNode) in root.Children)
        {
            if (importerNode is not YamlMappingNode importer ||
                !importer.Children.TryGetValue(KeySpriteSheet, out var ssNode) ||
                ssNode is not YamlMappingNode spriteSheet)
            {
                continue;
            }

            if (TryGetScalar(spriteSheet, KeySpriteId, out var singleId) &&
                AddressablesCatalogData.IsValidGuidHex(singleId.AsSpan()))
            {
                singleSpriteId = singleId;
            }

            if (spriteSheet.Children.TryGetValue(KeySprites, out var spritesNode) &&
                spritesNode is YamlSequenceNode spritesSeq)
            {
                foreach (var item in spritesSeq.Children)
                {
                    if (item is not YamlMappingNode spriteMap)
                        continue;
                    if (!TryGetScalar(spriteMap, KeyName, out var spriteName) || string.IsNullOrEmpty(spriteName))
                        continue;
                    if (!TryGetScalar(spriteMap, KeySpriteId, out var spriteId) ||
                        !AddressablesCatalogData.IsValidGuidHex(spriteId.AsSpan()))
                    {
                        continue;
                    }

                    spriteIds ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    spriteIds.TryAdd(spriteName, spriteId);
                }
            }

            break;
        }

        return true;
    }

    private static bool TryParseMetaHeaderFast(string metaPath, out UnityGuid guid, out bool isFolder)
    {
        guid = default;
        isFolder = false;
        var hasGuid = false;
        var lineNumber = 0;

        foreach (var rawLine in File.ReadLines(metaPath))
        {
            lineNumber++;
            var line = rawLine.AsSpan();
            if (!hasGuid && line.StartsWith("guid:", StringComparison.Ordinal))
            {
                var hex = line["guid:".Length..].Trim();
                if (AddressablesCatalogData.IsValidGuidHex(hex))
                {
                    guid = UnityGuid.Parse(hex.ToString());
                    hasGuid = true;
                }

                continue;
            }

            if (line.StartsWith("folderAsset:", StringComparison.Ordinal))
            {
                var val = line["folderAsset:".Length..].Trim();
                if (val.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    isFolder = true;
                    return true;
                }

                continue;
            }

            if (hasGuid && lineNumber >= 4)
                return true;
        }

        return hasGuid;
    }

    private static bool TryGetScalar(YamlMappingNode map, YamlScalarNode key, out string value)
    {
        if (map.Children.TryGetValue(key, out var node) && node is YamlScalarNode { Value: { } val })
        {
            value = val;
            return true;
        }

        value = string.Empty;
        return false;
    }

    [GeneratedRegex(@"^(.+)_(\d+)$")]
    private static partial Regex NumericSuffixRegex();
}
