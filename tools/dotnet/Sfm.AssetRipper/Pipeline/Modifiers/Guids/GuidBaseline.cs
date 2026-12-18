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
    private readonly HashSet<UnityGuid> _claimed = [];

    public int AssetCount => _exactPaths.Count;

    public static GuidBaseline Load(string unityProjectDir, ILogger logger)
    {
        var baseline = new GuidBaseline();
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
            if (!TryParseMetaFile(metaPath, parseSprites, out var guid, out var isFolder, out var spriteIds))
                continue;

            if (isFolder || guid.IsZero)
                continue;

            baseline.AddEntry(relAssetLower, guid, spriteIds);
        }

        foreach (var group in baseline._pathGroups.Values)
            group.Sort(static (a, b) => a.SlotIndex.CompareTo(b.SlotIndex));

        logger.LogInformation(
            "Loaded {Count} baseline asset GUID(s) from {Path}",
            baseline._exactPaths.Count,
            rootDir);

        return baseline;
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

        spriteId = string.Empty;
        return false;
    }

    private void AddEntry(string relAssetLower, UnityGuid guid, Dictionary<string, string>? spriteIds)
    {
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
        out Dictionary<string, string>? spriteIds)
    {
        guid = default;
        isFolder = false;
        spriteIds = null;

        var hasGuid = false;
        var inSpritesSection = false;
        string? currentSpriteName = null;
        var lineNumber = 0;

        foreach (var rawLine in File.ReadLines(metaPath))
        {
            lineNumber++;
            var line = rawLine.AsSpan();
            if (!hasGuid && line.StartsWith("guid:", StringComparison.Ordinal))
            {
                var hex = line["guid:".Length..].Trim();
                if (IsValidHexGuid(hex))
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

            if (!inSpritesSection)
            {
                if (line.Trim().Equals("sprites:", StringComparison.Ordinal))
                    inSpritesSection = true;
                continue;
            }

            // Inside TextureImporter spriteSheet.sprites list: capture name + spriteID pairs.
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                currentSpriteName = null;
                trimmed = trimmed[2..].TrimStart();
            }

            if (trimmed.StartsWith("name:", StringComparison.Ordinal))
            {
                currentSpriteName = UnquoteYamlScalar(trimmed["name:".Length..].Trim());
            }
            else if (currentSpriteName is not null && trimmed.StartsWith("spriteID:", StringComparison.Ordinal))
            {
                var id = UnquoteYamlScalar(trimmed["spriteID:".Length..].Trim());
                if (IsValidHexGuid(id.AsSpan()))
                {
                    spriteIds ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    spriteIds.TryAdd(currentSpriteName, id);
                }
            }
            else if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                inSpritesSection = false;
            }
        }

        return hasGuid;
    }

    private static bool IsValidHexGuid(ReadOnlySpan<char> value)
    {
        if (value.Length != 32)
            return false;

        foreach (var ch in value)
        {
            var isHex = (ch >= '0' && ch <= '9') ||
                        (ch >= 'a' && ch <= 'f') ||
                        (ch >= 'A' && ch <= 'F');
            if (!isHex)
                return false;
        }

        return true;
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
