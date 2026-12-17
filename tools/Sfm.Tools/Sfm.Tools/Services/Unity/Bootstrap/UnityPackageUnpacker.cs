using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Services.Unity.Bootstrap;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnpackUnityPackageResult(
    string PackageFile,
    string IncludePrefix,
    int FilesWritten,
    int MetasWritten,
    int DirsCreated);

public interface IUnityPackageUnpacker
{
    UnpackUnityPackageResult UnpackUnityPackage(
        string unitypackagePath,
        string targetDir,
        string includePrefix,
        bool dryRun);

    List<UnpackUnityPackageResult> UnpackConfiguredResources(
        ResolvedUnityBootstrapConfig config,
        ILogger logger);
}

public sealed class UnityPackageUnpacker(IUnityProjectFixesService fixes) : IUnityPackageUnpacker
{
    private readonly IUnityProjectFixesService _fixes = fixes;

    private sealed class PackageAssetBucket
    {
        public string? Pathname;
        public byte[]? Asset;
        public byte[]? Meta;
    }

    public UnpackUnityPackageResult UnpackUnityPackage(
        string unitypackagePath,
        string targetDir,
        string includePrefix,
        bool dryRun)
    {
        var buckets = ReadPackageBuckets(unitypackagePath);
        var resolvedTarget = PathSafety.NormalizeDirectoryPath(targetDir);
        var normalizedPrefix = PathSafety.NormalizeRelativePath(includePrefix).TrimEnd('/');

        var matchedDirs = new List<(string Pathname, PackageAssetBucket Bucket)>();
        var matchedFiles = new List<(string Pathname, PackageAssetBucket Bucket)>();

        foreach (var bucket in buckets.Values)
        {
            if (bucket.Pathname is null) continue;
            var pathname = ValidateUnityPackagePathname(bucket.Pathname, resolvedTarget);
            if (!string.Equals(pathname, normalizedPrefix, StringComparison.Ordinal) &&
                !pathname.StartsWith($"{normalizedPrefix}/", StringComparison.Ordinal))
            {
                continue;
            }

            if (bucket.Asset is not null)
                matchedFiles.Add((pathname, bucket));
            else
                matchedDirs.Add((pathname, bucket));
        }

        var dirsCreated = 0;
        var filesWritten = 0;
        var metasWritten = 0;

        foreach (var (pathname, bucket) in matchedDirs)
        {
            var dest = PathSafety.ResolveWithin(resolvedTarget, pathname);
            if (!dryRun)
            {
                Directory.CreateDirectory(dest);
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent))
                    _fixes.EnsureFolderMetaTree(resolvedTarget, parent, dryRun: false);
                if (bucket.Meta is not null)
                    File.WriteAllBytes($"{dest}.meta", bucket.Meta);
            }

            dirsCreated++;
            if (bucket.Meta is not null) metasWritten++;
        }

        foreach (var (pathname, bucket) in matchedFiles)
        {
            var dest = PathSafety.ResolveWithin(resolvedTarget, pathname);
            if (!dryRun)
            {
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                    _fixes.EnsureFolderMetaTree(resolvedTarget, parent, dryRun: false);
                }

                File.WriteAllBytes(dest, bucket.Asset!);
                if (bucket.Meta is not null)
                    File.WriteAllBytes($"{dest}.meta", bucket.Meta);
            }

            filesWritten++;
            if (bucket.Meta is not null) metasWritten++;
        }

        return new UnpackUnityPackageResult(unitypackagePath, normalizedPrefix, filesWritten, metasWritten, dirsCreated);
    }

    public List<UnpackUnityPackageResult> UnpackConfiguredResources(
        ResolvedUnityBootstrapConfig config,
        ILogger logger)
    {
        if (config.UnpackPackageResources.Count == 0)
            return [];

        var cacheDir = Path.Combine(config.TargetDir, "Library", "PackageCache");
        if (!Directory.Exists(cacheDir))
        {
            if (config.DryRun)
            {
                logger.LogInformation("Skipping package resource unpack in dry-run (absent {CacheDir}).", cacheDir);
                return [];
            }

            throw new DirectoryNotFoundException(
                $"PackageCache directory not found for unpackPackageResources: '{cacheDir}'.");
        }

        var results = new List<UnpackUnityPackageResult>(config.UnpackPackageResources.Count);
        foreach (var spec in config.UnpackPackageResources)
        {
            var pkgFile = FindMatchingUnityPackage(cacheDir, spec);
            if (pkgFile is null)
            {
                if (config.DryRun)
                {
                    logger.LogInformation(
                        "Skipping absent package resource in dry-run: {Prefix} ({Glob})",
                        spec.PackagePrefix,
                        spec.UnitypackageGlob);
                    continue;
                }

                throw new FileNotFoundException(
                    $"No unitypackage matching '{spec.UnitypackageGlob}' under '{cacheDir}/{spec.PackagePrefix}*'.");
            }

            var res = UnpackUnityPackage(pkgFile, config.TargetDir, spec.IncludePrefix, config.DryRun);
            logger.LogInformation(
                "Unpacked '{Prefix}' from {RelPkg}: files={Files}, metas={Metas}, dirs={Dirs}",
                spec.IncludePrefix,
                PathSafety.GetRelativeUnixPath(cacheDir, pkgFile),
                res.FilesWritten,
                res.MetasWritten,
                res.DirsCreated);
            results.Add(res);
        }

        return results;
    }

    private static Dictionary<string, PackageAssetBucket> ReadPackageBuckets(string unitypackagePath)
    {
        var buckets = new Dictionary<string, PackageAssetBucket>(StringComparer.Ordinal);
        using var fileStream = File.OpenRead(unitypackagePath);
        using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var tarReader = new TarReader(gzipStream);

        while (tarReader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;

            var cleanName = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            var slash = cleanName.IndexOf('/');
            if (slash < 0) continue;

            var key = cleanName[..slash];
            var leaf = cleanName[(slash + 1)..];
            if (leaf is not ("pathname" or "asset" or "asset.meta"))
                continue;

            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = new PackageAssetBucket();
                buckets[key] = bucket;
            }

            var data = ReadEntryBytes(entry);
            if (leaf == "pathname")
                bucket.Pathname = Encoding.UTF8.GetString(data);
            else if (leaf == "asset")
                bucket.Asset = data;
            else
                bucket.Meta = data;
        }

        return buckets;
    }

    private static byte[] ReadEntryBytes(TarEntry entry)
    {
        if (entry.DataStream is null)
            return [];
        using var ms = new MemoryStream();
        entry.DataStream.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ValidateUnityPackagePathname(string rawPathname, string resolvedTargetDir)
    {
        var nlIdx = rawPathname.IndexOfAny(['\r', '\n']);
        var firstLine = (nlIdx >= 0 ? rawPathname[..nlIdx] : rawPathname).Trim();
        var normalized = firstLine.StartsWith("./", StringComparison.Ordinal) ? firstLine[2..] : firstLine;

        if (string.IsNullOrEmpty(normalized) ||
            normalized.Contains('\0') ||
            normalized.Contains('\\') ||
            normalized.StartsWith('/') ||
            (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':'))
        {
            throw new InvalidDataException($"Unsafe pathname in unitypackage (path traversal rejected): '{firstLine}'.");
        }

        try
        {
            var safeRel = PathSafety.NormalizeRelativePath(normalized);
            _ = PathSafety.ResolveWithin(resolvedTargetDir, safeRel);
            return safeRel;
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(
                $"Unsafe pathname in unitypackage (path traversal rejected): '{firstLine}'.", ex);
        }
    }

    private static string? FindMatchingUnityPackage(string cacheDir, UnpackPackageResourceSpec spec)
    {
        var pkgDirs = Directory.EnumerateDirectories(cacheDir)
            .Where(d => Path.GetFileName(d).StartsWith(spec.PackagePrefix, StringComparison.Ordinal))
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();

        var rx = UnityBootstrapGlob.GlobToRegex(spec.UnitypackageGlob);
        foreach (var pkgDir in pkgDirs)
        {
            var matches = new List<string>();
            foreach (var filePath in Directory.EnumerateFiles(pkgDir, "*", SearchOption.AllDirectories))
            {
                var rel = PathSafety.GetRelativeUnixPath(pkgDir, filePath);
                var baseName = Path.GetFileName(filePath);
                if (rx.IsMatch(rel) || rx.IsMatch(baseName))
                    matches.Add(filePath);
            }

            if (matches.Count > 0)
            {
                matches.Sort(StringComparer.Ordinal);
                return matches[0];
            }
        }

        return null;
    }
}
