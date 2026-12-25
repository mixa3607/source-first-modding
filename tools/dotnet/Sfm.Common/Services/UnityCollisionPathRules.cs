using System.Collections.Immutable;
using Sfm.Common.Services.Addressables;

namespace Sfm.Common.Services;

/// <summary>
/// Shared <c>&lt;guidPrefix&gt;/</c> collision subdirectory rules used across
/// <c>Sfm.AssetRipper</c> and <c>Sfm.Tools</c>.
/// </summary>
public static class UnityCollisionPathRules
{
    public static readonly ImmutableArray<int> CollisionPrefixLengths = [8, 12, 16, 32];

    /// <summary>
    /// Returns true if <paramref name="segment"/> is a valid collision subdirectory prefix
    /// (length in <see cref="CollisionPrefixLengths"/>) matching the start of <paramref name="guidHex"/>.
    /// </summary>
    public static bool IsCollisionSubdirectorySegment(string segment, string guidHex) =>
        AddressablesCatalogData.IsValidGuidHex(guidHex) &&
        CollisionPrefixLengths.Contains(segment.Length) &&
        guidHex.StartsWith(segment, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Strips a trailing <c>&lt;guidPrefix&gt;</c> collision subdirectory from
    /// <paramref name="normalizedDir"/> when it matches <paramref name="guidHex"/>
    /// and the resulting parent directory is outside <c>Resources/</c>.
    /// </summary>
    public static bool TryStripCollisionSubdirectory(
        string normalizedDir,
        string guidHex,
        out string parentDir)
    {
        var dir = normalizedDir.Replace('\\', '/').TrimEnd('/');
        var slash = dir.LastIndexOf('/');
        if (slash < 0)
        {
            parentDir = string.Empty;
            return false;
        }

        var lastSegment = dir[(slash + 1)..];
        if (!IsCollisionSubdirectorySegment(lastSegment, guidHex))
        {
            parentDir = string.Empty;
            return false;
        }

        var candidateParent = dir[..slash];
        if (UnityResourcePathRules.IsUnderResources(candidateParent))
        {
            parentDir = string.Empty;
            return false;
        }

        parentDir = candidateParent;
        return true;
    }
}
