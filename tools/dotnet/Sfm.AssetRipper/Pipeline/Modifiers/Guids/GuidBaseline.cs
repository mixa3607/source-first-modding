using System.Text.RegularExpressions;
using AssetRipper.Primitives;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal sealed partial class GuidBaseline
{
    internal readonly record struct BaselineSlot(UnityGuid Guid, int SlotIndex);

    private readonly Dictionary<string, UnityGuid> _exactPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<BaselineSlot>> _pathGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _spriteIdsByTexturePath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _singleSpriteIdByTexturePath = new(StringComparer.Ordinal);
    private readonly HashSet<UnityGuid> _allGuids = [];
    private readonly HashSet<UnityGuid> _claimed;

    private GuidBaseline(HashSet<UnityGuid> claimed)
    {
        _claimed = claimed;
    }

    public int AssetCount => _exactPaths.Count;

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
            if (!relMeta.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                continue;

            var relAssetLower = relMeta[..^".meta".Length].ToLowerInvariant();
            var parseSprites = IsTextureAssetPath(relAssetLower);
            if (!TryParseMetaFile(metaPath, parseSprites, out var guid, out var isFolder, out var spriteIds, out var singleSpriteId))
                continue;

            if (isFolder || guid.IsZero)
                continue;

            baseline.AddEntry(relAssetLower, guid, spriteIds, singleSpriteId);
        }

        foreach (var group in baseline._pathGroups.Values)
            group.Sort(static (a, b) => a.SlotIndex.CompareTo(b.SlotIndex));

        logger.LogInformation(
            "Loaded {Count} baseline asset GUID(s) from {Path}",
            baseline._exactPaths.Count,
            rootDir);

        return baseline;
    }

    public bool ContainsGuid(UnityGuid guid) => !guid.IsZero && _allGuids.Contains(guid);

    public int? TryFindSlotIndex(string normalizedGroupPath, UnityGuid guid)
    {
        if (!_pathGroups.TryGetValue(normalizedGroupPath, out var slots))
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

    public IReadOnlyList<BaselineSlot> GetUnclaimedSlots(string normalizedGroupPath)
    {
        if (!_pathGroups.TryGetValue(normalizedGroupPath, out var slots))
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
        AddGroupSlot(relAssetLower, new BaselineSlot(guid, SlotIndex: -1));

        var lastSlash = relAssetLower.LastIndexOf('/');
        var dir = lastSlash >= 0 ? relAssetLower[..lastSlash] : string.Empty;
        var fileName = lastSlash >= 0 ? relAssetLower[(lastSlash + 1)..] : relAssetLower;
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
            AddGroupSlot(groupKey, new BaselineSlot(guid, slotIndex));
        }

        if (spriteIds is { Count: > 0 })
            _spriteIdsByTexturePath[relAssetLower] = spriteIds;
        else if (!string.IsNullOrEmpty(singleSpriteId))
            _singleSpriteIdByTexturePath[relAssetLower] = singleSpriteId;
    }

    private void AddGroupSlot(string groupKey, BaselineSlot slot)
    {
        if (!_pathGroups.TryGetValue(groupKey, out var list))
        {
            list = [];
            _pathGroups[groupKey] = list;
        }

        list.Add(slot);
    }

    private static bool IsTextureAssetPath(string relAssetLower) =>
        relAssetLower.EndsWith(".png", StringComparison.Ordinal) ||
        relAssetLower.EndsWith(".tga", StringComparison.Ordinal) ||
        relAssetLower.EndsWith(".jpg", StringComparison.Ordinal) ||
        relAssetLower.EndsWith(".jpeg", StringComparison.Ordinal) ||
        relAssetLower.EndsWith(".exr", StringComparison.Ordinal) ||
        relAssetLower.EndsWith(".bmp", StringComparison.Ordinal) ||
        relAssetLower.EndsWith(".texture2d", StringComparison.Ordinal);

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

        var hasGuid = false;
        var inSpriteSheet = false;
        var spriteSheetIndent = 0;
        var inSpritesSection = false;
        var spritesIndent = 0;
        string? currentSpriteName = null;
        var lineNumber = 0;

        foreach (var rawLine in File.ReadLines(metaPath))
        {
            lineNumber++;
            var line = rawLine.AsSpan();
            if (!hasGuid && line.StartsWith("guid:", StringComparison.Ordinal))
            {
                var hex = line["guid:".Length..].Trim();
                if (GuidHex.IsValid(hex))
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

            // For non-texture .meta files, guid and folderAsset always appear in the header.
            if (!parseSprites && hasGuid && lineNumber >= 4)
                return true;

            if (!parseSprites)
                continue;

            var trimmed = line.TrimStart();
            if (trimmed.IsEmpty)
                continue;

            var indent = line.Length - trimmed.Length;

            if (!inSpriteSheet)
            {
                if (trimmed.TrimEnd().Equals("spriteSheet:", StringComparison.Ordinal))
                {
                    inSpriteSheet = true;
                    spriteSheetIndent = indent;
                }

                continue;
            }

            if (indent <= spriteSheetIndent)
            {
                inSpriteSheet = false;
                inSpritesSection = false;
                currentSpriteName = null;
                continue;
            }

            if (inSpritesSection)
            {
                // Exit sprites list once indentation returns to or above sprites: (except list items at spritesIndent).
                if (indent < spritesIndent || (indent == spritesIndent && !trimmed.StartsWith("- ", StringComparison.Ordinal)))
                {
                    inSpritesSection = false;
                    currentSpriteName = null;
                }
                else
                {
                    var item = trimmed;
                    if (item.StartsWith("- ", StringComparison.Ordinal))
                    {
                        currentSpriteName = null;
                        item = item[2..].TrimStart();
                    }

                    if (item.StartsWith("name:", StringComparison.Ordinal))
                    {
                        currentSpriteName = UnquoteYamlScalar(item["name:".Length..].Trim());
                    }
                    else if (currentSpriteName is not null && item.StartsWith("spriteID:", StringComparison.Ordinal))
                    {
                        var id = UnquoteYamlScalar(item["spriteID:".Length..].Trim());
                        if (GuidHex.IsValid(id.AsSpan()))
                        {
                            spriteIds ??= new Dictionary<string, string>(StringComparer.Ordinal);
                            spriteIds.TryAdd(currentSpriteName, id);
                        }
                    }

                    continue;
                }
            }

            if (trimmed.TrimEnd().Equals("sprites:", StringComparison.Ordinal))
            {
                inSpritesSection = true;
                spritesIndent = indent;
                currentSpriteName = null;
            }
            else if (singleSpriteId is null && trimmed.StartsWith("spriteID:", StringComparison.Ordinal))
            {
                // SpriteMode.Single stores its SpriteID directly on spriteSheet.spriteID.
                var id = UnquoteYamlScalar(trimmed["spriteID:".Length..].Trim());
                if (GuidHex.IsValid(id.AsSpan()))
                    singleSpriteId = id;
            }
        }

        return hasGuid;
    }

    private static string UnquoteYamlScalar(ReadOnlySpan<char> value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '\'' && value[^1] == '\'') || (value[0] == '"' && value[^1] == '"')))
        {
            return value[1..^1].ToString();
        }

        return value.ToString();
    }

    [GeneratedRegex(@"^(.+)_(\d+)$")]
    private static partial Regex NumericSuffixRegex();
}
