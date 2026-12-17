namespace Sfm.Tools.Services;

internal static class PathSafety
{
    public static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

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
        var fullRoot = NormalizeDirectoryPath(rootDir);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));

        if (!IsWithinRoot(fullRoot, fullPath))
            throw new InvalidDataException($"Path '{relativePath}' escapes root '{fullRoot}'.");

        return fullPath;
    }

    public static bool IsWithinRoot(string rootDir, string candidatePath, bool allowEqual = false)
    {
        var normalizedRoot = NormalizeDirectoryPath(rootDir);
        var normalizedCandidate = NormalizeDirectoryPath(candidatePath);

        if (allowEqual && string.Equals(normalizedCandidate, normalizedRoot, StringComparison.Ordinal))
            return true;

        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(rootPrefix, StringComparison.Ordinal);
    }

    public static bool IsSymbolicLink(string path) =>
        new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;

    public static void EnsureNoSymlinks(string rootDir, string fullPath, bool checkLeaf = true)
    {
        var normalizedRoot = NormalizeDirectoryPath(rootDir);
        var normalizedFull = Path.GetFullPath(fullPath);

        if (IsSymbolicLink(normalizedRoot))
            throw new IOException($"Directory is a symbolic link: {normalizedRoot}");

        if (checkLeaf && IsSymbolicLink(normalizedFull))
            throw new IOException($"Path is a symbolic link: {normalizedFull}");

        var current = Path.GetDirectoryName(normalizedFull);
        while (!string.IsNullOrEmpty(current))
        {
            var normalizedCurrent = NormalizeDirectoryPath(current);
            if (string.Equals(normalizedCurrent, normalizedRoot, StringComparison.Ordinal))
                break;
            if (!normalizedCurrent.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                break;

            if (IsSymbolicLink(normalizedCurrent))
                throw new IOException($"Directory is a symbolic link: {normalizedCurrent}");

            current = Path.GetDirectoryName(normalizedCurrent);
        }
    }
}
