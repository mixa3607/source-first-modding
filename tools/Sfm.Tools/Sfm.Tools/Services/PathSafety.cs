namespace Sfm.Tools.Services;

internal static class PathSafety
{
    public static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string NormalizeRelativePath(string rawPath, bool allowEmptySegments = false)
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

        var splitOptions = allowEmptySegments ? StringSplitOptions.RemoveEmptyEntries : StringSplitOptions.None;
        var parts = normalized.Split('/', splitOptions);
        if (parts.Length == 0)
            throw new InvalidDataException($"Relative path cannot be empty: '{rawPath}'.");

        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part))
                throw new InvalidDataException($"Path contains empty segment: '{rawPath}'.");
            if (part is "." or "..")
                throw new InvalidDataException($"Path escapes root directory: '{rawPath}'.");
        }

        return string.Join('/', parts);
    }

    public static string ResolveWithin(
        string rootDir,
        string relativePath,
        bool allowEqual = false,
        bool checkSymlinks = false)
    {
        var fullRoot = NormalizeDirectoryPath(rootDir);
        string fullPath;
        if (allowEqual && string.Equals(relativePath.Trim(), ".", StringComparison.Ordinal))
        {
            fullPath = fullRoot;
        }
        else
        {
            var normalized = NormalizeRelativePath(relativePath);
            fullPath = Path.GetFullPath(Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        }

        if (!IsWithinRoot(fullRoot, fullPath, allowEqual))
            throw new InvalidDataException($"Path '{relativePath}' escapes root '{fullRoot}'.");

        if (checkSymlinks)
            EnsureNoSymlinks(fullRoot, fullPath);

        return fullPath;
    }

    public static string GetRelativeUnixPath(string rootDir, string fullPath) =>
        Path.GetRelativePath(NormalizeDirectoryPath(rootDir), Path.GetFullPath(fullPath)).Replace('\\', '/');

    public static bool TryGetRelativeUnixPath(
        string rootDir,
        string fullPath,
        out string relativePath,
        bool allowEqual = false)
    {
        if (!IsWithinRoot(rootDir, fullPath, allowEqual))
        {
            relativePath = string.Empty;
            return false;
        }

        relativePath = GetRelativeUnixPath(rootDir, fullPath);
        return true;
    }

    public static bool PathsOverlap(string pathA, string pathB) =>
        IsWithinRoot(pathA, pathB, allowEqual: true) || IsWithinRoot(pathB, pathA, allowEqual: true);

    public static bool IsWithinRoot(string rootDir, string candidatePath, bool allowEqual = false)
    {
        var normalizedRoot = NormalizeDirectoryPath(rootDir);
        var normalizedCandidate = NormalizeDirectoryPath(candidatePath);

        if (allowEqual && string.Equals(normalizedCandidate, normalizedRoot, StringComparison.Ordinal))
            return true;

        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(rootPrefix, StringComparison.Ordinal);
    }

    public static bool IsSymbolicLink(string path)
    {
        var fileInfo = new FileInfo(path);
        if (fileInfo.LinkTarget is not null)
            return true;
        if (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return true;

        var dirInfo = new DirectoryInfo(path);
        if (dirInfo.LinkTarget is not null)
            return true;
        return dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    public static void EnsureNoSymlinksToFsRoot(string path)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(path)); dir is not null; dir = dir.Parent)
        {
            if (dir.LinkTarget is not null || (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException($"Directory is a symbolic link: {dir.FullName}");
        }
    }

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
