using System.Text;

namespace Sfm.Common.Services;

public static class FileOps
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

    public static void WriteAllTextUtf8IfChanged(string destinationPath, string content, Encoding? encoding = null)
    {
        var enc = encoding ?? Utf8NoBom;
        var preamble = enc.GetPreamble();
        var body = enc.GetBytes(content);
        byte[] bytes;
        if (preamble.Length == 0)
        {
            bytes = body;
        }
        else
        {
            bytes = new byte[preamble.Length + body.Length];
            Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
            Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
        }

        if (File.Exists(destinationPath))
        {
            var existing = File.ReadAllBytes(destinationPath);
            if (existing.AsSpan().SequenceEqual(bytes))
                return;
        }

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllBytes(destinationPath, bytes);
    }

    public static void CopyFileIfChanged(string srcPath, string destPath)
    {
        if (File.Exists(destPath) && FilesAreIdentical(srcPath, destPath))
            return;

        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.Copy(srcPath, destPath, overwrite: true);
    }

    private static bool FilesAreIdentical(string pathA, string pathB)
    {
        var infoA = new FileInfo(pathA);
        var infoB = new FileInfo(pathB);
        if (infoA.Length != infoB.Length)
            return false;

        using var streamA = File.OpenRead(pathA);
        using var streamB = File.OpenRead(pathB);
        var bufA = new byte[65_536];
        var bufB = new byte[65_536];
        while (true)
        {
            var readA = streamA.ReadAtLeast(bufA, bufA.Length, throwOnEndOfStream: false);
            var readB = streamB.ReadAtLeast(bufB, bufB.Length, throwOnEndOfStream: false);
            if (readA != readB)
                return false;
            if (readA == 0)
                return true;
            if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readB)))
                return false;
        }
    }

    public static void PruneEmptyDirectories(string rootDir)
    {
        if (!Directory.Exists(rootDir))
            return;

        foreach (var dir in Directory.EnumerateDirectories(rootDir))
        {
            if (new DirectoryInfo(dir).LinkTarget is not null)
                continue;

            PruneEmptyDirectories(dir);
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    public static List<string> EnumerateFilesDeterministic(
        string rootDir,
        IReadOnlySet<string> extensions,
        bool skipDotDirs = true,
        bool skipBuildDirs = false,
        bool skipTildeDirs = false)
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
                if (skipTildeDirs && name.EndsWith('~'))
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
