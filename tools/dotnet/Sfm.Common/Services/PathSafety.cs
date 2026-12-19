namespace Sfm.Common.Services;

public static class PathSafety
{
    public static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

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
}
