namespace Sfm.Common.Services;

/// <summary>
/// Shared Unity <c>Resources/</c> path predicates used consistently across
/// <c>Sfm.AssetRipper</c> and <c>Sfm.Tools</c>.
/// </summary>
public static class UnityResourcePathRules
{
    /// <summary>
    /// Returns true if <paramref name="path"/> is a <c>Resources</c> folder or resides inside one
    /// (case-insensitive segment check across forward/back slashes).
    /// </summary>
    public static bool IsUnderResources(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/').ToLowerInvariant();
        return normalized.Equals("resources", StringComparison.Ordinal) ||
               normalized.StartsWith("resources/", StringComparison.Ordinal) ||
               normalized.Contains("/resources/", StringComparison.Ordinal) ||
               normalized.EndsWith("/resources", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true if any segment in a relative path is hidden (starts with <c>.</c>) or
    /// Unity-ignored (ends with <c>~</c>).
    /// </summary>
    public static bool HasIgnoredUnitySegment(string relativePath)
    {
        foreach (var segment in relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.StartsWith('.') || segment.EndsWith('~'))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts the Unity runtime <c>Resources.Load</c> key (relative path under a non-Editor
    /// <c>Resources/</c> folder without file extension) if <paramref name="assetRelPath"/> is a
    /// runtime resource file; otherwise returns false.
    /// </summary>
    public static bool TryExtractRuntimeResourceKey(string assetRelPath, out string resourceKey)
    {
        resourceKey = string.Empty;
        var normalized = assetRelPath.Replace('\\', '/').TrimStart('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
            return false;

        var resourcesIdx = -1;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var seg = segments[i];
            if (seg.StartsWith('.') || seg.EndsWith('~') ||
                string.Equals(seg, "Editor", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.Equals(seg, "Resources", StringComparison.OrdinalIgnoreCase))
            {
                resourcesIdx = i;
                break;
            }
        }

        if (resourcesIdx < 0)
            return false;

        for (var i = resourcesIdx + 1; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (seg.StartsWith('.') || seg.EndsWith('~'))
                return false;
        }

        var fileName = segments[^1];
        if (fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relUnderRes = string.Join('/', segments[(resourcesIdx + 1)..]);
        var ext = Path.GetExtension(relUnderRes);
        resourceKey = string.IsNullOrEmpty(ext) ? relUnderRes : relUnderRes[..^ext.Length];
        return resourceKey.Length > 0;
    }

    /// <summary>
    /// Returns true if <paramref name="dirRelPath"/> is a runtime <c>Resources</c> directory or
    /// a subdirectory beneath one (excluding Editor, hidden, and <c>~</c>-suffixed folders).
    /// </summary>
    public static bool IsRuntimeResourcesDirOrSubdir(string dirRelPath)
    {
        var normalized = dirRelPath.Replace('\\', '/').Trim('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var inResources = false;
        foreach (var seg in segments)
        {
            if (seg.StartsWith('.') || seg.EndsWith('~'))
                return false;
            if (!inResources && string.Equals(seg, "Editor", StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.Equals(seg, "Resources", StringComparison.OrdinalIgnoreCase))
                inResources = true;
        }

        return inResources;
    }
}
