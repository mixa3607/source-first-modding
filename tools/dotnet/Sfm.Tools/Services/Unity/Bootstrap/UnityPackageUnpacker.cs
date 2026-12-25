using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Unity.Bootstrap;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnpackUnityPackageResult(
    string PackageFile,
    string IncludePrefix,
    int FilesWritten,
    int MetasWritten,
    int DirsCreated,
    int SkippedShadowedFiles = 0);

public sealed class UnityPackageUnpacker(
    UnityProjectFixesService fixes,
    ILogger<UnityPackageUnpacker> logger)
{
    private readonly UnityProjectFixesService _fixes = fixes;
    private readonly ILogger<UnityPackageUnpacker> _logger = logger;

    private sealed class PackageAssetBucket
    {
        public string? Pathname;
        public byte[]? Asset;
        public byte[]? Meta;
    }

    internal UnpackUnityPackageResult UnpackUnityPackage(
        string unitypackagePath,
        string targetDir,
        string includePrefix,
        bool dryRun)
    {
        var buckets = ReadPackageBuckets(unitypackagePath);
        var resolvedTarget = PathSafety.NormalizeDirectoryPath(targetDir);
        var normalizedPrefix = includePrefix.Trim().Replace('\\', '/').TrimEnd('/');

        var matchedDirs = new List<(string Pathname, PackageAssetBucket Bucket)>();
        var matchedFiles = new List<(string Pathname, PackageAssetBucket Bucket)>();

        foreach (var bucket in buckets.Values)
        {
            if (bucket.Pathname is null) continue;
            var pathname = NormalizeUnityPackagePathname(bucket.Pathname);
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

        matchedDirs.Sort((a, b) => string.CompareOrdinal(a.Pathname, b.Pathname));
        matchedFiles.Sort((a, b) => string.CompareOrdinal(a.Pathname, b.Pathname));

        var existingResources = UnityProjectFixesService.CollectAssetRuntimeResources(resolvedTarget);
        var filesToUnpack = new List<(string Pathname, PackageAssetBucket Bucket)>(matchedFiles.Count);
        var skippedShadowed = new List<(string Pathname, string ExistingPath)>();
        var normalizedPrefixWithSlash = $"{normalizedPrefix}/";

        foreach (var item in matchedFiles)
        {
            if (existingResources.Count > 0 &&
                item.Pathname.StartsWith("Assets/", StringComparison.Ordinal) &&
                UnityResourcePathRules.TryExtractRuntimeResourceKey(item.Pathname, out var resKey) &&
                existingResources.TryGetValue(resKey, out var existingPaths))
            {
                var itemExt = Path.GetExtension(item.Pathname);
                var conflicting = existingPaths.FirstOrDefault(p =>
                    !string.Equals(p, item.Pathname, StringComparison.OrdinalIgnoreCase) &&
                    !p.StartsWith(normalizedPrefixWithSlash, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetExtension(p), itemExt, StringComparison.OrdinalIgnoreCase));
                if (conflicting is not null)
                {
                    skippedShadowed.Add((item.Pathname, conflicting));
                    continue;
                }
            }

            filesToUnpack.Add(item);
        }

        if (skippedShadowed.Count > 0)
        {
            foreach (var (pkgPath, existingPath) in skippedShadowed)
            {
                _logger.LogInformation(
                    "Skipping shadowed package resource '{PackagePath}' (already provided by '{ExistingPath}').",
                    pkgPath,
                    existingPath);
            }
        }

        var dirsToUnpack = new List<(string Pathname, PackageAssetBucket Bucket)>(matchedDirs.Count);
        foreach (var item in matchedDirs)
        {
            if (item.Pathname.StartsWith("Assets/", StringComparison.Ordinal) &&
                UnityResourcePathRules.IsRuntimeResourcesDirOrSubdir(item.Pathname))
            {
                var prefixWithSlash = item.Pathname + "/";
                if (!filesToUnpack.Any(f => f.Pathname.StartsWith(prefixWithSlash, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }

            dirsToUnpack.Add(item);
        }

        var dirsCreated = 0;
        var filesWritten = 0;
        var metasWritten = 0;

        foreach (var (pathname, bucket) in dirsToUnpack)
        {
            var dest = Path.Combine(resolvedTarget, pathname.Replace('/', Path.DirectorySeparatorChar));
            if (!dryRun)
            {
                Directory.CreateDirectory(dest);
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent))
                    _fixes.EnsureFolderMetaTree(resolvedTarget, parent);
                if (bucket.Meta is not null && !string.Equals(pathname, "Assets", StringComparison.Ordinal))
                    File.WriteAllBytes($"{dest}.meta", bucket.Meta);
            }

            dirsCreated++;
            if (bucket.Meta is not null && !string.Equals(pathname, "Assets", StringComparison.Ordinal))
                metasWritten++;
        }

        foreach (var (pathname, bucket) in filesToUnpack)
        {
            var dest = Path.Combine(resolvedTarget, pathname.Replace('/', Path.DirectorySeparatorChar));
            if (!dryRun)
            {
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                    _fixes.EnsureFolderMetaTree(resolvedTarget, parent);
                }

                File.WriteAllBytes(dest, bucket.Asset!);
                if (bucket.Meta is not null)
                    File.WriteAllBytes($"{dest}.meta", bucket.Meta);
            }

            filesWritten++;
            if (bucket.Meta is not null) metasWritten++;
        }

        return new UnpackUnityPackageResult(
            unitypackagePath,
            normalizedPrefix,
            filesWritten,
            metasWritten,
            dirsCreated,
            skippedShadowed.Count);
    }

    public List<UnpackUnityPackageResult> UnpackConfiguredResources(ResolvedUnityBootstrapConfig config)
    {
        if (config.UnpackPackageResources.Count == 0)
            return [];

        var cacheDir = Path.Combine(config.TargetDir, "Library", "PackageCache");
        if (!Directory.Exists(cacheDir))
        {
            if (config.DryRun)
            {
                _logger.LogInformation("Skipping package resource unpack in dry-run (absent {CacheDir}).", cacheDir);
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
                    _logger.LogInformation(
                        "Skipping absent package resource in dry-run: {Prefix} ({Glob})",
                        spec.PackagePrefix,
                        spec.UnitypackageGlob);
                    continue;
                }

                throw new FileNotFoundException(
                    $"No unitypackage matching '{spec.UnitypackageGlob}' under '{cacheDir}/{spec.PackagePrefix}*'.");
            }

            var res = UnpackUnityPackage(pkgFile, config.TargetDir, spec.IncludePrefix, config.DryRun);
            _logger.LogInformation(
                "Unpacked '{Prefix}' from {RelPkg}: files={Files}, metas={Metas}, dirs={Dirs}, skippedShadowed={SkippedShadowed}",
                spec.IncludePrefix,
                PathSafety.GetRelativeUnixPath(cacheDir, pkgFile),
                res.FilesWritten,
                res.MetasWritten,
                res.DirsCreated,
                res.SkippedShadowedFiles);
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

    private static string NormalizeUnityPackagePathname(string rawPathname)
    {
        var nlIdx = rawPathname.IndexOfAny(['\r', '\n']);
        var firstLine = (nlIdx >= 0 ? rawPathname[..nlIdx] : rawPathname).Trim().TrimStart('\uFEFF');
        if (firstLine.StartsWith("./", StringComparison.Ordinal))
            firstLine = firstLine[2..];
        return firstLine.Replace('\\', '/').TrimEnd('/');
    }

    private static string? FindMatchingUnityPackage(string cacheDir, UnpackPackageResourceSpec spec)
    {
        var pkgDirs = Directory.EnumerateDirectories(cacheDir)
            .Where(d => Path.GetFileName(d).StartsWith(spec.PackagePrefix, StringComparison.Ordinal))
            .OrderBy(d => d, StringComparer.Ordinal);

        var rx = UnityBootstrapGlob.GlobToRegex(spec.UnitypackageGlob);
        foreach (var pkgDir in pkgDirs)
        {
            var match = Directory.EnumerateFiles(pkgDir, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal)
                .FirstOrDefault(filePath =>
                {
                    var rel = PathSafety.GetRelativeUnixPath(pkgDir, filePath);
                    return rx.IsMatch(rel) || rx.IsMatch(Path.GetFileName(filePath));
                });

            if (match is not null)
                return match;
        }

        return null;
    }
}
