using Sfm.Tools.Services;

namespace Sfm.Tools.Commands.Unity;

internal static class UnityProjectPaths
{
    public static string NormalizeRelativePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new InvalidDataException("Relative path cannot be empty.");
        if (rawPath.Contains('\0'))
            throw new InvalidDataException($"Path contains NUL byte: '{rawPath}'.");

        var normalized = rawPath.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized))
            throw new InvalidDataException($"Path must be relative: '{rawPath}'.");
        if (normalized.Length >= 2 && normalized[1] == ':')
            throw new InvalidDataException($"Path must not contain a drive prefix: '{rawPath}'.");

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            throw new InvalidDataException($"Relative path cannot be empty: '{rawPath}'.");

        foreach (var part in parts)
        {
            if (part is "." or "..")
                throw new InvalidDataException($"Path escapes root directory: '{rawPath}'.");
        }

        return string.Join('/', parts);
    }

    public static string ResolveWithin(string rootDir, string relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        var fullRoot = PathSafety.NormalizeDirectoryPath(rootDir);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));

        if (!PathSafety.IsWithinRoot(fullRoot, fullPath))
            throw new InvalidDataException($"Path '{relativePath}' escapes root '{fullRoot}'.");

        return fullPath;
    }

    public static void EnsureNoSymlinksInAncestors(string rootDir, string fullPath) =>
        PathSafety.EnsureNoSymlinks(rootDir, fullPath, checkLeaf: false);

    public static void EnsureNoSymlinks(string rootDir, string fullPath) =>
        PathSafety.EnsureNoSymlinks(rootDir, fullPath, checkLeaf: true);
}
