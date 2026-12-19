using System.Text;
using AssetRipper.IO.Files;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;

namespace Sfm.AssetRipper.Pipeline;

internal sealed class CaseInsensitiveExportFileSystem : FileSystem
{
    private readonly string _rootDir;
    private readonly ILogger _logger;
    private readonly Lock _sync = new();
    private readonly Dictionary<(string ParentCanonical, string LowerSegment), string> _canonicalDirs = new();
    private readonly Dictionary<string, string> _filesByLowerPath = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedCollisions = new(StringComparer.Ordinal);
    private int _caseCollisionsResolved;

    public CaseInsensitiveExportFileSystem(string rootDir, ILogger logger)
    {
        _rootDir = PathSafety.NormalizeDirectoryPath(rootDir);
        _logger = logger;
        File = new ExportFileImplementation(this);
        Directory = new ExportDirectoryImplementation(this);
        Path = new ExportPathImplementation(this);
    }

    public int CaseCollisionsResolved
    {
        get
        {
            lock (_sync)
                return _caseCollisionsResolved;
        }
    }

    public override FileImplementation File { get; }

    public override DirectoryImplementation Directory { get; }

    public override PathImplementation Path { get; }

    public override string TemporaryDirectory
    {
        get => LocalFileSystem.Instance.TemporaryDirectory;
        set => LocalFileSystem.Instance.TemporaryDirectory = value;
    }

    private bool IsUnderRoot(string path) =>
        PathSafety.IsWithinRoot(_rootDir, path, allowEqual: true);

    private string ResolveDirectoryPath(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!PathSafety.TryGetRelativeUnixPath(_rootDir, full, out var rel, allowEqual: true) ||
            rel is "" or ".")
        {
            return full;
        }

        lock (_sync)
        {
            var current = _rootDir;
            foreach (var segment in rel.Split('/'))
            {
                var key = (current, segment.ToLowerInvariant());
                if (!_canonicalDirs.TryGetValue(key, out var canonical))
                {
                    canonical = segment;
                    _canonicalDirs[key] = canonical;
                }

                current = System.IO.Path.Combine(current, canonical);
            }

            return current;
        }
    }

    private string ResolveFilePath(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!IsUnderRoot(full))
            return full;

        var dir = System.IO.Path.GetDirectoryName(full);
        var name = System.IO.Path.GetFileName(full);
        if (string.IsNullOrEmpty(dir))
            return full;

        return System.IO.Path.Combine(ResolveDirectoryPath(dir), name);
    }

    private string ResolveExistingFilePath(string path)
    {
        var resolved = ResolveFilePath(path);
        if (!IsUnderRoot(resolved))
            return resolved;

        lock (_sync)
        {
            return _filesByLowerPath.TryGetValue(resolved.ToLowerInvariant(), out var existing)
                ? existing
                : resolved;
        }
    }

    private string ResolveAndRecordWritePath(string path)
    {
        var resolved = ResolveFilePath(path);
        if (!IsUnderRoot(resolved))
            return resolved;

        string? redirectedFrom = null;
        string target;
        lock (_sync)
        {
            var lowerKey = resolved.ToLowerInvariant();
            if (_filesByLowerPath.TryGetValue(lowerKey, out var existing))
            {
                target = existing;
                if (!string.Equals(existing, resolved, StringComparison.Ordinal))
                    redirectedFrom = resolved;
            }
            else
            {
                _filesByLowerPath[lowerKey] = resolved;
                target = resolved;
            }
        }

        if (redirectedFrom is not null)
        {
            _logger.LogWarning(
                "Redirected case-colliding direct write '{Requested}' -> '{Existing}' for NTFS safety",
                PathSafety.GetRelativeUnixPath(_rootDir, redirectedFrom),
                PathSafety.GetRelativeUnixPath(_rootDir, target));
        }

        return target;
    }

    private string ResolveAndRemoveRecordedFile(string path)
    {
        var resolved = ResolveFilePath(path);
        if (!IsUnderRoot(resolved))
            return resolved;

        lock (_sync)
        {
            var lowerKey = resolved.ToLowerInvariant();
            if (_filesByLowerPath.Remove(lowerKey, out var existing))
                return existing;

            return resolved;
        }
    }

    private bool FileExistsCaseInsensitive(string path)
    {
        var resolved = ResolveFilePath(path);
        if (LocalFileSystem.Instance.File.Exists(resolved))
            return true;

        if (!IsUnderRoot(resolved))
            return false;

        string? existing;
        var shouldLogCollision = false;
        lock (_sync)
        {
            var lowerKey = resolved.ToLowerInvariant();
            if (!_filesByLowerPath.TryGetValue(lowerKey, out existing))
                return false;

            if (!string.Equals(existing, resolved, StringComparison.Ordinal) &&
                _reportedCollisions.Add($"{existing}\0{resolved}"))
            {
                _caseCollisionsResolved++;
                shouldLogCollision = true;
            }
        }

        if (shouldLogCollision)
        {
            var rel = PathSafety.GetRelativeUnixPath(_rootDir, resolved);
            if (IsUnderResources(rel))
            {
                _logger.LogWarning(
                    "Case collision inside Resources/: '{Path}' conflicts with '{Existing}'; disambiguating for NTFS",
                    rel,
                    PathSafety.GetRelativeUnixPath(_rootDir, existing));
            }
        }

        return true;
    }

    internal static bool IsUnderResources(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/').ToLowerInvariant();
        return normalized.Equals("resources", StringComparison.Ordinal) ||
               normalized.StartsWith("resources/", StringComparison.Ordinal) ||
               normalized.Contains("/resources/", StringComparison.Ordinal) ||
               normalized.EndsWith("/resources", StringComparison.Ordinal);
    }

    private sealed class ExportFileImplementation(CaseInsensitiveExportFileSystem parent) : FileImplementation(parent)
    {
        private readonly CaseInsensitiveExportFileSystem _parent = parent;

        public override Stream Create(string path) =>
            LocalFileSystem.Instance.File.Create(_parent.ResolveAndRecordWritePath(path));

        public override void Delete(string path) =>
            LocalFileSystem.Instance.File.Delete(_parent.ResolveAndRemoveRecordedFile(path));

        public override bool Exists(string path) => _parent.FileExistsCaseInsensitive(path);

        public override Stream OpenRead(string path) =>
            LocalFileSystem.Instance.File.OpenRead(_parent.ResolveExistingFilePath(path));

        public override Stream OpenWrite(string path) =>
            LocalFileSystem.Instance.File.OpenWrite(_parent.ResolveAndRecordWritePath(path));

        public override byte[] ReadAllBytes(string path) =>
            LocalFileSystem.Instance.File.ReadAllBytes(_parent.ResolveExistingFilePath(path));

        public override string ReadAllText(string path) =>
            LocalFileSystem.Instance.File.ReadAllText(_parent.ResolveExistingFilePath(path));

        public override string ReadAllText(string path, Encoding encoding) =>
            LocalFileSystem.Instance.File.ReadAllText(_parent.ResolveExistingFilePath(path), encoding);

        public override void WriteAllBytes(string path, ReadOnlySpan<byte> bytes) =>
            LocalFileSystem.Instance.File.WriteAllBytes(_parent.ResolveAndRecordWritePath(path), bytes);

        public override void WriteAllText(string path, ReadOnlySpan<char> contents) =>
            LocalFileSystem.Instance.File.WriteAllText(_parent.ResolveAndRecordWritePath(path), contents);

        public override void WriteAllText(string path, ReadOnlySpan<char> contents, Encoding encoding) =>
            LocalFileSystem.Instance.File.WriteAllText(_parent.ResolveAndRecordWritePath(path), contents, encoding);
    }

    private sealed class ExportDirectoryImplementation(CaseInsensitiveExportFileSystem parent) : DirectoryImplementation(parent)
    {
        private readonly CaseInsensitiveExportFileSystem _parent = parent;

        public override void Create(string path) =>
            LocalFileSystem.Instance.Directory.Create(_parent.ResolveDirectoryPath(path));

        public override void Delete(string path) =>
            LocalFileSystem.Instance.Directory.Delete(_parent.ResolveDirectoryPath(path));

        public override bool Exists(string path) =>
            LocalFileSystem.Instance.Directory.Exists(_parent.ResolveDirectoryPath(path));

        public override IEnumerable<string> EnumerateDirectories(string path, string searchPattern, SearchOption searchOption) =>
            LocalFileSystem.Instance.Directory.EnumerateDirectories(_parent.ResolveDirectoryPath(path), searchPattern, searchOption);

        public override IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) =>
            LocalFileSystem.Instance.Directory.EnumerateFiles(_parent.ResolveDirectoryPath(path), searchPattern, searchOption);

        public override string[] GetDirectories(string path, string searchPattern, SearchOption searchOption) =>
            LocalFileSystem.Instance.Directory.GetDirectories(_parent.ResolveDirectoryPath(path), searchPattern, searchOption);

        public override string[] GetFiles(string path, string searchPattern, SearchOption searchOption) =>
            LocalFileSystem.Instance.Directory.GetFiles(_parent.ResolveDirectoryPath(path), searchPattern, searchOption);

        public override IEnumerable<string> EnumerateDirectories(string path, string searchPattern) =>
            LocalFileSystem.Instance.Directory.EnumerateDirectories(_parent.ResolveDirectoryPath(path), searchPattern);

        public override IEnumerable<string> EnumerateFiles(string path, string searchPattern) =>
            LocalFileSystem.Instance.Directory.EnumerateFiles(_parent.ResolveDirectoryPath(path), searchPattern);

        public override string[] GetDirectories(string path, string searchPattern) =>
            LocalFileSystem.Instance.Directory.GetDirectories(_parent.ResolveDirectoryPath(path), searchPattern);

        public override string[] GetFiles(string path, string searchPattern) =>
            LocalFileSystem.Instance.Directory.GetFiles(_parent.ResolveDirectoryPath(path), searchPattern);

        public override IEnumerable<string> EnumerateDirectories(string path) =>
            LocalFileSystem.Instance.Directory.EnumerateDirectories(_parent.ResolveDirectoryPath(path));

        public override IEnumerable<string> EnumerateFiles(string path) =>
            LocalFileSystem.Instance.Directory.EnumerateFiles(_parent.ResolveDirectoryPath(path));

        public override string[] GetDirectories(string path) =>
            LocalFileSystem.Instance.Directory.GetDirectories(_parent.ResolveDirectoryPath(path));

        public override string[] GetFiles(string path) =>
            LocalFileSystem.Instance.Directory.GetFiles(_parent.ResolveDirectoryPath(path));
    }

    private sealed class ExportPathImplementation(CaseInsensitiveExportFileSystem parent) : PathImplementation(parent)
    {
        public override string GetFullPath(string path) => LocalFileSystem.Instance.Path.GetFullPath(path);

        public override bool IsPathRooted(ReadOnlySpan<char> path) => LocalFileSystem.Instance.Path.IsPathRooted(path);
    }
}
