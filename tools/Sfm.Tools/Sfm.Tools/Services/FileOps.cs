using System.Text;

namespace Sfm.Tools.Services;

internal static class FileOps
{
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    public static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    public static void WriteAtomic(string destinationPath, Action<string> writeTempFile)
    {
        var fullDestination = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{fullDestination}.{Guid.NewGuid():N}.tmp";
        try
        {
            writeTempFile(tempPath);
            File.Move(tempPath, fullDestination, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    public static void WriteAllTextUtf8(string destinationPath, string content, Encoding? encoding = null)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(destinationPath, content, encoding ?? Utf8NoBom);
    }

    public static void PruneEmptyDirectories(string rootDir)
    {
        if (!Directory.Exists(rootDir))
            return;

        foreach (var dir in Directory.EnumerateDirectories(rootDir))
        {
            if (PathSafety.IsSymbolicLink(dir))
                continue;

            PruneEmptyDirectories(dir);
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
    }

    public static List<string> EnumerateFilesDeterministic(
        string rootDir,
        IReadOnlySet<string> extensions,
        bool skipDotDirs = true,
        bool skipBuildDirs = false)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(rootDir));

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (skipDotDirs && name.StartsWith('.'))
                    continue;
                if (skipBuildDirs &&
                    (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if (extensions.Contains(Path.GetExtension(file)))
                    files.Add(Path.GetFullPath(file));
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }
}
