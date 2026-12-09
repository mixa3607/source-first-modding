using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Config;

namespace Sfm.Tools.Commands.Lfs;

public sealed class LfsArchiveService
{
    private const string LfsPointerHeader = "version https://git-lfs.github.com/spec/v1";
    private const int MaxLfsPointerBytes = 1024;

    private readonly ILogger<LfsArchiveService> _logger;
    private readonly IRepoConfigService _configService;

    public LfsArchiveService(
        ILogger<LfsArchiveService> logger,
        IRepoConfigService configService)
    {
        _logger = logger;
        _configService = configService;
    }

    public List<ResolvedLfsArchive> LoadManifest(string? filterName)
    {
        var config = _configService.Load(Environment.CurrentDirectory, new ConfigLoadOptions(Tool: "lfs"));
        var repoRoot = config.RepoRoot;
        var manifest = config.Bind<LfsManifest>("lfs");
        if (manifest.Archives.Count == 0)
        {
            throw new InvalidOperationException("Configuration section 'lfs.archives' defines no archives.");
        }

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new List<ResolvedLfsArchive>(manifest.Archives.Count);
        var normalizedRepoRoot = NormalizeDirPath(repoRoot);

        foreach (var entry in manifest.Archives)
        {
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                throw new InvalidOperationException("Archive entry is missing a name.");
            }

            if (!seenNames.Add(entry.Name))
            {
                throw new InvalidOperationException($"Duplicate archive name in manifest: {entry.Name}");
            }

            var archiveFull = ResolveInsideRoot(repoRoot, normalizedRepoRoot, entry.Archive, $"{entry.Name}.archive");
            var sourceFull = ResolveInsideRoot(repoRoot, normalizedRepoRoot, entry.Source, $"{entry.Name}.source");

            if (string.Equals(NormalizeDirPath(sourceFull), normalizedRepoRoot, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Archive '{entry.Name}' source cannot be the repository root.");
            }

            if (IsPathInside(archiveFull, sourceFull))
            {
                throw new InvalidOperationException(
                    $"Archive '{entry.Name}' output '{entry.Archive}' cannot be inside source '{entry.Source}'.");
            }

            resolved.Add(new ResolvedLfsArchive
            {
                Name = entry.Name,
                ArchiveRelativePath = entry.Archive,
                SourceRelativePath = entry.Source,
                ArchiveFullPath = archiveFull,
                SourceFullPath = sourceFull,
            });
        }

        if (!string.IsNullOrWhiteSpace(filterName))
        {
            var matched = resolved.Where(a => string.Equals(a.Name, filterName, StringComparison.Ordinal)).ToList();
            if (matched.Count == 0)
            {
                var known = string.Join(", ", resolved.Select(a => a.Name));
                throw new ArgumentException($"Unknown archive '{filterName}'. Known archives: {known}");
            }

            return matched;
        }

        return resolved;
    }

    public LfsArchiveResult Diff(ResolvedLfsArchive entry)
    {
        var archiveExists = File.Exists(entry.ArchiveFullPath);
        var sourceExists = Directory.Exists(entry.SourceFullPath);

        if (archiveExists && IsLfsPointer(entry.ArchiveFullPath))
        {
            return new LfsArchiveResult
            {
                Name = entry.Name,
                Status = "lfs-pointer",
                Archive = entry.ArchiveRelativePath,
                Source = entry.SourceRelativePath,
                Message = "Archive is an unfetched Git LFS pointer. Run 'git lfs pull' first.",
            };
        }

        if (!archiveExists && !sourceExists)
        {
            return new LfsArchiveResult
            {
                Name = entry.Name,
                Status = "missing-both",
                Archive = entry.ArchiveRelativePath,
                Source = entry.SourceRelativePath,
                Message = "Neither archive nor source directory exists.",
            };
        }

        if (!archiveExists)
        {
            var sourceFiles = ScanSourceFiles(entry.SourceFullPath);
            return new LfsArchiveResult
            {
                Name = entry.Name,
                Status = "missing-archive",
                Archive = entry.ArchiveRelativePath,
                Source = entry.SourceRelativePath,
                FileCount = sourceFiles.Count,
                TotalBytes = sourceFiles.Values.Sum(f => f.Size),
                Added = sourceFiles.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            };
        }

        if (!sourceExists)
        {
            var archiveFiles = ScanArchiveFiles(entry.ArchiveFullPath);
            return new LfsArchiveResult
            {
                Name = entry.Name,
                Status = "missing-source",
                Archive = entry.ArchiveRelativePath,
                Source = entry.SourceRelativePath,
                FileCount = archiveFiles.Count,
                TotalBytes = archiveFiles.Values.Sum(f => f.Size),
                Deleted = archiveFiles.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            };
        }

        var src = ScanSourceFiles(entry.SourceFullPath);
        var arc = ScanArchiveFiles(entry.ArchiveFullPath);
        var (added, modified, deleted) = Compare(src, arc);

        var inSync = added.Count == 0 && modified.Count == 0 && deleted.Count == 0;
        return new LfsArchiveResult
        {
            Name = entry.Name,
            Status = inSync ? "in-sync" : "changed",
            Archive = entry.ArchiveRelativePath,
            Source = entry.SourceRelativePath,
            FileCount = src.Count,
            TotalBytes = src.Values.Sum(f => f.Size),
            Added = added.Count > 0 ? added : null,
            Modified = modified.Count > 0 ? modified : null,
            Deleted = deleted.Count > 0 ? deleted : null,
        };
    }

    public LfsArchiveResult Pack(ResolvedLfsArchive entry, bool force)
    {
        if (!Directory.Exists(entry.SourceFullPath))
        {
            throw new DirectoryNotFoundException(
                $"Source directory for '{entry.Name}' does not exist: {entry.SourceFullPath}");
        }

        var archiveExists = File.Exists(entry.ArchiveFullPath);
        if (archiveExists && IsLfsPointer(entry.ArchiveFullPath) && !force)
        {
            throw new InvalidOperationException(
                $"Archive '{entry.ArchiveRelativePath}' is an unfetched Git LFS pointer. " +
                "Run 'git lfs pull' first or pass --force to overwrite it.");
        }

        var src = ScanSourceFiles(entry.SourceFullPath);
        if (archiveExists && !IsLfsPointer(entry.ArchiveFullPath) && !force)
        {
            var arc = ScanArchiveFiles(entry.ArchiveFullPath);
            var (added, modified, deleted) = Compare(src, arc);
            if (added.Count == 0 && modified.Count == 0 && deleted.Count == 0)
            {
                _logger.LogInformation("Archive '{Name}' is already in sync, skipping pack.", entry.Name);
                return new LfsArchiveResult
                {
                    Name = entry.Name,
                    Status = "in-sync",
                    Action = "skipped",
                    Archive = entry.ArchiveRelativePath,
                    Source = entry.SourceRelativePath,
                    FileCount = src.Count,
                    TotalBytes = src.Values.Sum(f => f.Size),
                };
            }
        }

        var archiveDir = Path.GetDirectoryName(entry.ArchiveFullPath);
        if (!string.IsNullOrEmpty(archiveDir))
        {
            Directory.CreateDirectory(archiveDir);
        }

        var tempPath = $"{entry.ArchiveFullPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            _logger.LogInformation("Packing '{Name}' ({Count} files) into {Archive}",
                entry.Name, src.Count, entry.ArchiveRelativePath);

            using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var tarWriter = new TarWriter(fileStream, TarEntryFormat.Gnu, leaveOpen: false))
            {
                foreach (var relPath in src.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    var fullPath = Path.Combine(entry.SourceFullPath, relPath.Replace('/', Path.DirectorySeparatorChar));
                    var tarEntry = new GnuTarEntry(TarEntryType.RegularFile, relPath)
                    {
                        ModificationTime = DateTimeOffset.UnixEpoch,
                        AccessTime = DateTimeOffset.UnixEpoch,
                        ChangeTime = DateTimeOffset.UnixEpoch,
                        Uid = 0,
                        Gid = 0,
                        UserName = string.Empty,
                        GroupName = string.Empty,
                        Mode = GetNormalizedMode(fullPath),
                    };

                    using var input = File.OpenRead(fullPath);
                    tarEntry.DataStream = input;
                    tarWriter.WriteEntry(tarEntry);
                }
            }

            File.Move(tempPath, entry.ArchiveFullPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            throw;
        }

        return new LfsArchiveResult
        {
            Name = entry.Name,
            Status = "in-sync",
            Action = "packed",
            Archive = entry.ArchiveRelativePath,
            Source = entry.SourceRelativePath,
            FileCount = src.Count,
            TotalBytes = src.Values.Sum(f => f.Size),
        };
    }

    public LfsArchiveResult Unpack(ResolvedLfsArchive entry, bool clean)
    {
        if (!File.Exists(entry.ArchiveFullPath))
        {
            throw new FileNotFoundException(
                $"Archive for '{entry.Name}' does not exist: {entry.ArchiveFullPath}", entry.ArchiveFullPath);
        }

        if (IsLfsPointer(entry.ArchiveFullPath))
        {
            throw new InvalidOperationException(
                $"Archive '{entry.ArchiveRelativePath}' is an unfetched Git LFS pointer. Run 'git lfs pull' first.");
        }

        // First pass: validate all entries before mutating the destination.
        var archiveFiles = ScanArchiveFiles(entry.ArchiveFullPath);
        Directory.CreateDirectory(entry.SourceFullPath);

        var existingSource = ScanSourceFiles(entry.SourceFullPath);
        var written = new List<string>();
        var skippedCount = 0;

        var normalizedSourceRoot = NormalizeDirPath(entry.SourceFullPath);

        using (var fileStream = File.OpenRead(entry.ArchiveFullPath))
        using (var tarReader = new TarReader(fileStream, leaveOpen: false))
        {
            while (tarReader.GetNextEntry() is { } tarEntry)
            {
                if (tarEntry.EntryType == TarEntryType.Directory)
                {
                    continue;
                }

                var relPath = NormalizeAndValidateEntryPath(tarEntry.Name, entry.ArchiveRelativePath);
                var targetFull = ResolveInsideRoot(entry.SourceFullPath, normalizedSourceRoot, relPath, relPath);
                var expected = archiveFiles[relPath];

                if (existingSource.TryGetValue(relPath, out var current)
                    && current.Size == expected.Size
                    && string.Equals(current.Sha256, expected.Sha256, StringComparison.Ordinal))
                {
                    skippedCount++;
                    continue;
                }

                var targetDir = Path.GetDirectoryName(targetFull);
                if (!string.IsNullOrEmpty(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                if (File.Exists(targetFull))
                {
                    File.Delete(targetFull);
                }

                using (var outStream = new FileStream(targetFull, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    tarEntry.DataStream?.CopyTo(outStream);
                }

                if (!OperatingSystem.IsWindows())
                {
                    var mode = tarEntry.Mode;
                    if (mode != UnixFileMode.None)
                    {
                        File.SetUnixFileMode(targetFull, mode);
                    }
                }

                written.Add(relPath);
            }
        }

        var extra = existingSource.Keys
            .Where(k => !archiveFiles.ContainsKey(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var deleted = new List<string>();
        if (clean && extra.Count > 0)
        {
            foreach (var relPath in extra)
            {
                var targetFull = ResolveInsideRoot(entry.SourceFullPath, normalizedSourceRoot, relPath, relPath);
                if (File.Exists(targetFull))
                {
                    File.Delete(targetFull);
                    deleted.Add(relPath);
                }
            }

            PruneEmptyDirectories(entry.SourceFullPath);
            extra.Clear();
        }

        _logger.LogInformation("Unpacked '{Name}': {Written} written, {Skipped} unchanged, {Deleted} deleted, {Extra} extra",
            entry.Name, written.Count, skippedCount, deleted.Count, extra.Count);

        return new LfsArchiveResult
        {
            Name = entry.Name,
            Status = extra.Count == 0 ? "in-sync" : "changed",
            Action = written.Count == 0 && deleted.Count == 0 ? "skipped" : "unpacked",
            Archive = entry.ArchiveRelativePath,
            Source = entry.SourceRelativePath,
            FileCount = archiveFiles.Count,
            TotalBytes = archiveFiles.Values.Sum(f => f.Size),
            Added = written.Count > 0 ? written : null,
            Deleted = deleted.Count > 0 ? deleted : null,
            Extra = extra.Count > 0 ? extra : null,
        };
    }

    public static bool IsLfsPointer(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0 || info.Length > MaxLfsPointerBytes)
        {
            return false;
        }

        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var firstLine = reader.ReadLine();
        return string.Equals(firstLine, LfsPointerHeader, StringComparison.Ordinal);
    }

    private static Dictionary<string, FileFingerprint> ScanSourceFiles(string sourceRoot)
    {
        var result = new Dictionary<string, FileFingerprint>(StringComparer.Ordinal);
        var rootInfo = new DirectoryInfo(sourceRoot);
        if (rootInfo.LinkTarget is not null)
        {
            throw new InvalidOperationException($"Source directory cannot be a symbolic link: {sourceRoot}");
        }

        var stack = new Stack<DirectoryInfo>();
        stack.Push(rootInfo);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var subDir in dir.EnumerateDirectories())
            {
                if (subDir.LinkTarget is not null)
                {
                    throw new InvalidOperationException($"Symbolic links are not supported in LFS archives: {subDir.FullName}");
                }

                stack.Push(subDir);
            }

            foreach (var file in dir.EnumerateFiles())
            {
                if (file.LinkTarget is not null)
                {
                    throw new InvalidOperationException($"Symbolic links are not supported in LFS archives: {file.FullName}");
                }

                var relPath = Path.GetRelativePath(sourceRoot, file.FullName).Replace('\\', '/');
                using var stream = file.OpenRead();
                var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
                result.Add(relPath, new FileFingerprint(file.Length, hash));
            }
        }

        return result;
    }

    private static Dictionary<string, FileFingerprint> ScanArchiveFiles(string archivePath)
    {
        var result = new Dictionary<string, FileFingerprint>(StringComparer.Ordinal);
        using var fileStream = File.OpenRead(archivePath);
        using var tarReader = new TarReader(fileStream, leaveOpen: false);

        while (tarReader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType == TarEntryType.Directory)
            {
                continue;
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                throw new InvalidOperationException(
                    $"Unsupported tar entry type '{entry.EntryType}' for '{entry.Name}' in '{archivePath}'.");
            }

            var relPath = NormalizeAndValidateEntryPath(entry.Name, archivePath);
            if (result.ContainsKey(relPath))
            {
                throw new InvalidOperationException($"Duplicate entry '{relPath}' in archive '{archivePath}'.");
            }

            string hash;
            if (entry.DataStream is null)
            {
                hash = Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty));
            }
            else
            {
                hash = Convert.ToHexStringLower(SHA256.HashData(entry.DataStream));
            }

            result.Add(relPath, new FileFingerprint(entry.Length, hash));
        }

        return result;
    }

    private static (List<string> Added, List<string> Modified, List<string> Deleted) Compare(
        Dictionary<string, FileFingerprint> source,
        Dictionary<string, FileFingerprint> archive)
    {
        var added = new List<string>();
        var modified = new List<string>();
        var deleted = new List<string>();

        foreach (var (path, srcFp) in source)
        {
            if (!archive.TryGetValue(path, out var arcFp))
            {
                added.Add(path);
            }
            else if (srcFp.Size != arcFp.Size || !string.Equals(srcFp.Sha256, arcFp.Sha256, StringComparison.Ordinal))
            {
                modified.Add(path);
            }
        }

        foreach (var path in archive.Keys)
        {
            if (!source.ContainsKey(path))
            {
                deleted.Add(path);
            }
        }

        added.Sort(StringComparer.Ordinal);
        modified.Sort(StringComparer.Ordinal);
        deleted.Sort(StringComparer.Ordinal);
        return (added, modified, deleted);
    }

    private static string NormalizeAndValidateEntryPath(string entryName, string archiveLabel)
    {
        var normalized = entryName.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith('/'))
        {
            throw new InvalidOperationException($"Invalid archive entry path '{entryName}' in '{archiveLabel}'.");
        }

        var segments = normalized.Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment is "." or "..")
            {
                throw new InvalidOperationException($"Unsafe archive entry path '{entryName}' in '{archiveLabel}'.");
            }
        }

        return normalized;
    }

    private static string ResolveInsideRoot(string root, string normalizedRoot, string relativePath, string label)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException($"Path '{label}' must be relative: {relativePath}");
        }

        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsPathInside(fullPath, normalizedRoot)
            && !string.Equals(NormalizeDirPath(fullPath), normalizedRoot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Path '{label}' escapes root directory: {relativePath}");
        }

        return fullPath;
    }

    private static bool IsPathInside(string candidatePath, string parentDirPath)
    {
        var normalizedParent = NormalizeDirPath(parentDirPath);
        var fullCandidate = Path.GetFullPath(candidatePath);
        return fullCandidate.StartsWith(normalizedParent, StringComparison.Ordinal);
    }

    private static string NormalizeDirPath(string path)
    {
        var full = Path.GetFullPath(path);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private static UnixFileMode GetNormalizedMode(string fullPath)
    {
        const UnixFileMode rw = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode rwx = rw | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        if (OperatingSystem.IsWindows())
        {
            return rw;
        }

        var mode = File.GetUnixFileMode(fullPath);
        return (mode & UnixFileMode.UserExecute) != 0 ? rwx : rw;
    }

    private static void PruneEmptyDirectories(string root)
    {
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            PruneEmptyDirectories(dir);
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
    }

    private readonly record struct FileFingerprint(long Size, string Sha256);
}
