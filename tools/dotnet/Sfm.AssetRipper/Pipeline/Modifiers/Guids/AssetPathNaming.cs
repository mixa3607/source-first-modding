using System.Text;
using AssetRipper.Assets;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using Sfm.Common.Services;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

/// <summary>
/// Single source of truth for deterministic asset path normalization, sanitized file naming,
/// UTF-8 filename truncation, <c>&lt;guidPrefix&gt;/</c> collision subdirectory allocation/parsing,
/// and canonical asset tie-breaking across <c>Sfm.AssetRipper</c>.
/// </summary>
internal static class AssetPathNaming
{
    public const int UnityMaxFileNameLength = FileSystem.MaxFileNameLength - 5; // ".meta".Length

    private static readonly int[] CollisionPrefixLengths = [8, 12, 16, 32];

    public static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().Trim('/').ToLowerInvariant();

    public static string NormalizeBestDirectory(IUnityObjectBase asset) =>
        NormalizePath(FileSystem.FixInvalidPathCharacters(asset.GetBestDirectory()));

    public static string NormalizeSanitizedFileName(IUnityObjectBase asset)
    {
        var name = asset.GetBestName();
        name = FileSystem.RemoveCloneSuffixes(name);
        name = FileSystem.RemoveInstanceSuffixes(name);
        name = name.Trim();
        return string.IsNullOrEmpty(name)
            ? asset.ClassName
            : FileSystem.FixInvalidFileNameCharacters(name);
    }

    public static string BuildPrimaryKey(IUnityObjectBase asset) =>
        BuildPrimaryKey(asset, NormalizeBestDirectory(asset));

    public static string BuildPrimaryKey(IUnityObjectBase asset, string normalizedDir)
    {
        var name = NormalizeSanitizedFileName(asset).ToLowerInvariant();
        return $"{asset.ClassID}|{normalizedDir}|{name}";
    }

    public static string BuildDiskGroupKey(
        IUnityObjectBase asset,
        string normalizedDir,
        string exportExtension,
        int maxFileNameLength)
    {
        var stem = NormalizeSanitizedFileName(asset);
        var ext = exportExtension.TrimStart('.');
        var fullName = $"{stem}.{ext}";
        if (Encoding.UTF8.GetByteCount(fullName) > maxFileNameLength)
        {
            var extWithDot = $".{ext}";
            var maxStemBytes = Math.Max(1, maxFileNameLength - Encoding.UTF8.GetByteCount(extWithDot));
            fullName = TruncateFileNameStemUtf8(stem, maxStemBytes) + extWithDot;
        }

        return $"{normalizedDir}/{fullName.ToLowerInvariant()}";
    }

    public static string TruncateFileNameStemUtf8(string value, int maxBytes)
    {
        var byteCount = 0;
        var lastValidIndex = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (byteCount + runeBytes > maxBytes)
                break;

            byteCount += runeBytes;
            lastValidIndex += rune.Utf16SequenceLength;
        }

        return value[..lastValidIndex];
    }

    public static string[] ComputeUniquePrefixes<T>(IReadOnlyList<T> group, Func<T, UnityGuid> guidSelector)
    {
        var hexGuids = new string[group.Count];
        for (var i = 0; i < group.Count; i++)
            hexGuids[i] = guidSelector(group[i]).ToString().ToLowerInvariant();

        var chosenLength = CollisionPrefixLengths[^1];
        foreach (var length in CollisionPrefixLengths)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var allUnique = true;
            for (var i = 0; i < hexGuids.Length; i++)
            {
                if (!seen.Add(hexGuids[i][..length]))
                {
                    allUnique = false;
                    break;
                }
            }

            if (allUnique)
            {
                chosenLength = length;
                break;
            }
        }

        var prefixes = new string[group.Count];
        for (var i = 0; i < hexGuids.Length; i++)
            prefixes[i] = hexGuids[i][..chosenLength];

        return prefixes;
    }

    public static int AllocateCollisionSubdirectories<T>(
        IEnumerable<IReadOnlyList<T>> collidingGroups,
        Func<T, UnityGuid> guidSelector,
        Action<T, string> assignSubdirectory)
    {
        var assignedCount = 0;
        foreach (var group in collidingGroups)
        {
            if (group.Count <= 1)
                continue;

            var prefixes = ComputeUniquePrefixes(group, guidSelector);
            for (var i = 0; i < group.Count; i++)
            {
                assignSubdirectory(group[i], prefixes[i]);
                assignedCount++;
            }
        }

        return assignedCount;
    }

    public static bool TryStripCollisionSubdirectory(string normalizedDirLower, UnityGuid guid, out string parentDir)
    {
        var slash = normalizedDirLower.LastIndexOf('/');
        if (slash < 0)
        {
            parentDir = string.Empty;
            return false;
        }

        var lastSegment = normalizedDirLower[(slash + 1)..];
        if (lastSegment.Length < CollisionPrefixLengths[0] || lastSegment.Length > CollisionPrefixLengths[^1])
        {
            parentDir = string.Empty;
            return false;
        }

        var guidHex = guid.ToString().ToLowerInvariant();
        if (!guidHex.StartsWith(lastSegment, StringComparison.Ordinal))
        {
            parentDir = string.Empty;
            return false;
        }

        parentDir = normalizedDirLower[..slash];
        return !UnityResourcePathRules.IsUnderResources(parentDir);
    }

    public static int CompareAssetTieBreak(IUnityObjectBase a, IUnityObjectBase b)
    {
        var cmp = string.CompareOrdinal(a.AssetBundleName ?? string.Empty, b.AssetBundleName ?? string.Empty);
        if (cmp != 0)
            return cmp;

        cmp = string.CompareOrdinal(a.Collection.Name, b.Collection.Name);
        if (cmp != 0)
            return cmp;

        return a.PathID.CompareTo(b.PathID);
    }
}
