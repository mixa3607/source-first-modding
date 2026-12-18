using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Upm;

internal sealed record UpmCatalogBuildOptions(
    string SourcesPath,
    string OutputPath,
    string? CacheDir,
    bool Refresh,
    int MaxConcurrency = 8);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UpmCatalogBuildResult(
    string SourcesPath,
    string OutputPath,
    int Packages,
    int Assemblies,
    int Types,
    long SizeBytes,
    IReadOnlyList<string> FailedPackages);

internal sealed class UpmCatalogBuilder(ILogger<UpmCatalogBuilder> logger)
{
    private const string RegistryEndpoint = "https://packages.unity.com";

    private static readonly JsonSerializerOptions CatalogWriteJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class SourceManifest
    {
        [JsonPropertyName("packages")]
        public List<SourcePackage> Packages { get; init; } = [];
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class SourcePackage
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("versions")]
        public List<string> Versions { get; init; } = [];

        [JsonPropertyName("versionsByUnity")]
        public Dictionary<string, string>? VersionsByUnity { get; init; }
    }

    private readonly ILogger<UpmCatalogBuilder> _logger = logger;

    public async Task<UpmCatalogBuildResult> BuildAsync(
        UpmCatalogBuildOptions options,
        CancellationToken cancellationToken)
    {
        var sourcesPath = Path.GetFullPath(options.SourcesPath);
        if (!File.Exists(sourcesPath))
            throw new FileNotFoundException($"UPM catalog sources file not found: {sourcesPath}", sourcesPath);

        var manifest = JsonSerializer.Deserialize<SourceManifest>(await File.ReadAllTextAsync(sourcesPath, cancellationToken))
                       ?? throw new InvalidDataException($"Failed to parse UPM catalog sources: {sourcesPath}");

        if (manifest.Packages.Count == 0)
            throw new InvalidDataException($"UPM catalog sources file contains no packages: {sourcesPath}");

        var outputPath = Path.GetFullPath(options.OutputPath);
        var cacheDir = string.IsNullOrWhiteSpace(options.CacheDir)
            ? Path.Combine(Path.GetTempPath(), "sfm-upm-catalog-cache")
            : Path.GetFullPath(options.CacheDir);
        Directory.CreateDirectory(cacheDir);

        using var http = new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(180);
        http.DefaultRequestHeaders.Add("User-Agent", "Sfm.AssetRipper-UpmCatalogBuilder");

        var concurrency = Math.Clamp(options.MaxConcurrency, 1, 16);
        var builtPackages = new ConcurrentBag<UpmCatalog.CatalogPackage>();
        var failedPackages = new ConcurrentBag<string>();

        _logger.LogInformation(
            "Building UPM catalog from {Count} pinned package(s) in {Sources} (cache: {Cache})",
            manifest.Packages.Count,
            sourcesPath,
            cacheDir);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = concurrency,
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            manifest.Packages,
            parallelOptions,
            async (spec, ct) =>
            {
                try
                {
                    var built = await BuildPackageAsync(http, spec, cacheDir, options.Refresh, ct);
                    if (built is not null)
                        builtPackages.Add(built);
                    else
                        failedPackages.Add(spec.Name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to build UPM catalog entry for {Package}", spec.Name);
                    failedPackages.Add(spec.Name);
                }
            });

        var sortedPackages = builtPackages
            .OrderBy(static p => p.Name, StringComparer.Ordinal)
            .ToList();
        var sortedFailures = failedPackages
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToList();

        if (sortedFailures.Count > 0)
        {
            throw new InvalidOperationException(
                $"Aborted writing UPM catalog because {sortedFailures.Count} pinned package(s) failed: {string.Join(", ", sortedFailures)}");
        }

        var doc = new UpmCatalog.CatalogDocument { Packages = sortedPackages };
        var outputDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDir))
            Directory.CreateDirectory(outputDir);

        var tempOutput = $"{outputPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = File.Create(tempOutput))
            await using (var gzip = new GZipStream(fs, CompressionLevel.Optimal))
            {
                await JsonSerializer.SerializeAsync(gzip, doc, CatalogWriteJsonOptions, cancellationToken);
            }

            File.Move(tempOutput, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempOutput))
                File.Delete(tempOutput);
        }

        var totalAssemblies = sortedPackages.Sum(static p => p.Assemblies.Count);
        var totalTypes = sortedPackages.Sum(static p => p.Assemblies.Values.Sum(static t => t.Count));
        var sizeBytes = new FileInfo(outputPath).Length;

        _logger.LogInformation(
            "Wrote UPM catalog to {Output}: {Packages} package(s), {Assemblies} assembly/assemblies, {Types} type(s), {Size} bytes ({Failed} failed)",
            outputPath,
            sortedPackages.Count,
            totalAssemblies,
            totalTypes,
            sizeBytes,
            sortedFailures.Count);

        return new UpmCatalogBuildResult(
            SourcesPath: sourcesPath,
            OutputPath: outputPath,
            Packages: sortedPackages.Count,
            Assemblies: totalAssemblies,
            Types: totalTypes,
            SizeBytes: sizeBytes,
            FailedPackages: sortedFailures);
    }

    private async Task<UpmCatalog.CatalogPackage?> BuildPackageAsync(
        HttpClient http,
        SourcePackage spec,
        string cacheDir,
        bool refresh,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(spec.Name) || spec.Versions.Count == 0)
            return null;

        var tarballUrls = await ResolveTarballUrlsAsync(http, spec.Name, spec.Versions, cancellationToken);
        if (tarballUrls is null)
            return null;

        var mergedAssemblies = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var version in spec.Versions)
        {
            if (!tarballUrls.TryGetValue(version, out var tarballUrl))
            {
                _logger.LogWarning("Pinned version {Package}@{Version} not found in Unity registry", spec.Name, version);
                return null;
            }

            var cachePath = Path.Combine(cacheDir, $"{spec.Name}-{version}.tgz");
            await DownloadTarballAsync(http, tarballUrl, cachePath, refresh, cancellationToken);

            var scanned = await ScanTarballAsync(cachePath, cancellationToken);
            if (scanned is null)
                continue;

            // Earlier versions in spec.Versions are primary; later versions backfill legacy assembly names & types.
            foreach (var (asmName, types) in scanned.Assemblies)
            {
                if (!mergedAssemblies.TryGetValue(asmName, out var targetTypes))
                {
                    targetTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    mergedAssemblies[asmName] = targetTypes;
                }

                foreach (var (typeKey, guid) in types)
                    targetTypes.TryAdd(typeKey, guid);
            }
        }

        if (mergedAssemblies.Count == 0)
        {
            _logger.LogInformation("Skipping {Package}: no runtime assemblies found", spec.Name);
            return null;
        }

        // Canonical sort for deterministic catalog output.
        var sortedAssemblies = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var asmName in mergedAssemblies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            var sortedTypes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var typeKey in mergedAssemblies[asmName].Keys.OrderBy(static k => k, StringComparer.Ordinal))
                sortedTypes[typeKey] = mergedAssemblies[asmName][typeKey];
            sortedAssemblies[asmName] = sortedTypes;
        }

        Dictionary<string, string>? sortedVersionsByUnity = null;
        if (spec.VersionsByUnity is { Count: > 0 })
        {
            sortedVersionsByUnity = spec.VersionsByUnity
                .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
        }

        _logger.LogDebug(
            "Indexed {Package}@{Version}: {Assemblies} assembly/assemblies, {Types} type(s)",
            spec.Name,
            spec.Versions[0],
            sortedAssemblies.Count,
            sortedAssemblies.Values.Sum(static t => t.Count));

        return new UpmCatalog.CatalogPackage
        {
            Name = spec.Name,
            Version = spec.Versions[0],
            VersionsByUnity = sortedVersionsByUnity,
            Assemblies = sortedAssemblies,
            FromPackageSource = false,
        };
    }

    private async Task<Dictionary<string, string>?> ResolveTarballUrlsAsync(
        HttpClient http,
        string packageName,
        IReadOnlyList<string> pinnedVersions,
        CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"{RegistryEndpoint}/{packageName}", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Unity registry returned {Status} for {Package}", (int)response.StatusCode, packageName);
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!doc.RootElement.TryGetProperty("versions", out var versionsElement) ||
            versionsElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var version in pinnedVersions)
        {
            if (versionsElement.TryGetProperty(version, out var versionNode) &&
                versionNode.TryGetProperty("dist", out var distNode) &&
                distNode.TryGetProperty("tarball", out var tarballNode) &&
                tarballNode.GetString() is { Length: > 0 } url)
            {
                result[version] = url;
            }
        }

        return result;
    }

    private static async Task DownloadTarballAsync(
        HttpClient http,
        string tarballUrl,
        string cachePath,
        bool refresh,
        CancellationToken cancellationToken)
    {
        if (!refresh && File.Exists(cachePath))
            return;

        using var response = await http.GetAsync(tarballUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = File.Create(tempPath))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            File.Move(tempPath, cachePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private static async Task<UpmCatalog.CatalogPackage?> ScanTarballAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-upm-scan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var rootWithSep = tempDir.EndsWith(Path.DirectorySeparatorChar)
                ? tempDir
                : tempDir + Path.DirectorySeparatorChar;

            await using (var file = File.OpenRead(archivePath))
            await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            using (var reader = new TarReader(gzip, leaveOpen: false))
            {
                while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
                {
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                        entry.DataStream is null)
                    {
                        continue;
                    }

                    var relative = NormalizeTarPath(entry.Name);
                    if (relative is null || !ShouldExtractEntry(relative))
                        continue;

                    var targetPath = Path.GetFullPath(Path.Combine(tempDir, relative));
                    if (!targetPath.StartsWith(rootWithSep, StringComparison.Ordinal))
                        continue;

                    var parentDir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    await using var output = File.Create(targetPath);
                    await entry.DataStream.CopyToAsync(output, cancellationToken);
                }
            }

            var pkgJsonPath = Path.Combine(tempDir, "package.json");
            return File.Exists(pkgJsonPath)
                ? PackageSourceScanner.TryScanPackage(pkgJsonPath, fromPackageSource: false)
                : null;
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string? NormalizeTarPath(string rawName)
    {
        var normalized = rawName.Replace('\\', '/').TrimStart('/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        if (normalized.StartsWith("package/", StringComparison.Ordinal))
            normalized = normalized["package/".Length..];
        if (string.IsNullOrEmpty(normalized))
            return null;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg is "." or "..")
                return null;
        }

        // Skip excluded directory segments (all segments except the filename).
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (PackageSourceScanner.IsExcludedDirectoryName(segments[i]))
                return null;
        }

        return Path.Combine(segments);
    }

    private static bool ShouldExtractEntry(string relativePath)
    {
        if (relativePath.Equals("package.json", StringComparison.OrdinalIgnoreCase))
            return true;

        return relativePath.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) ||
               relativePath.EndsWith(".asmdef.meta", StringComparison.OrdinalIgnoreCase) ||
               relativePath.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase) ||
               relativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
               relativePath.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) ||
               relativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
               relativePath.EndsWith(".dll.meta", StringComparison.OrdinalIgnoreCase);
    }
}
