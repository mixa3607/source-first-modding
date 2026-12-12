namespace Sfm.Tools.Services;

internal static class PathSafety
{
    public static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool IsWithinRoot(string rootDir, string candidatePath, bool allowEqual = false)
    {
        var normalizedRoot = NormalizeDirectoryPath(rootDir);
        var normalizedCandidate = NormalizeDirectoryPath(candidatePath);

        if (allowEqual && string.Equals(normalizedCandidate, normalizedRoot, StringComparison.Ordinal))
            return true;

        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(rootPrefix, StringComparison.Ordinal);
    }

    public static void EnsureNoSymlinks(string rootDir, string fullPath, bool checkLeaf = true)
    {
        var normalizedRoot = NormalizeDirectoryPath(rootDir);
        var normalizedFull = Path.GetFullPath(fullPath);

        if (Directory.Exists(normalizedRoot) && new DirectoryInfo(normalizedRoot).LinkTarget is not null)
            throw new IOException($"Directory is a symbolic link: {normalizedRoot}");

        if (checkLeaf)
        {
            if (File.Exists(normalizedFull) && new FileInfo(normalizedFull).LinkTarget is not null)
                throw new IOException($"File is a symbolic link: {normalizedFull}");
            if (Directory.Exists(normalizedFull) && new DirectoryInfo(normalizedFull).LinkTarget is not null)
                throw new IOException($"Directory is a symbolic link: {normalizedFull}");
        }

        var current = Path.GetDirectoryName(normalizedFull);
        while (!string.IsNullOrEmpty(current))
        {
            var normalizedCurrent = NormalizeDirectoryPath(current);
            if (string.Equals(normalizedCurrent, normalizedRoot, StringComparison.Ordinal))
                break;
            if (!normalizedCurrent.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                break;

            if (Directory.Exists(normalizedCurrent) && new DirectoryInfo(normalizedCurrent).LinkTarget is not null)
                throw new IOException($"Directory is a symbolic link: {normalizedCurrent}");

            current = Path.GetDirectoryName(normalizedCurrent);
        }
    }
}
