using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Config;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Sfm.Tools.Services.Unity.Plugins;

public interface IUnityPluginFetcher
{
    UnityPluginsManifest ParseManifest(string yamlText, string sourceLabel);

    Task<UnityPluginFetchResult> FetchAsync(
        string manifestPath,
        string installRoot,
        CancellationToken cancellationToken = default);
}

public sealed partial class UnityPluginFetcher(ILogger<UnityPluginFetcher> logger) : IUnityPluginFetcher, IDisposable
{
    private const string StampFileName = ".sfm-plugin-stamp.json";

    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .Build();

    private static readonly JsonSerializerOptions StampJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly ILogger<UnityPluginFetcher> _logger = logger;

    [GeneratedRegex(@"^[0-9a-f]{40}$")]
    private static partial Regex GitCommitRegex();

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class PluginStamp
    {
        public int SchemaVersion { get; set; } = 1;
        public string SpecSha256 { get; set; } = "";
        public SortedDictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
    }

    public void Dispose() => _httpClient.Dispose();

    public UnityPluginsManifest ParseManifest(string yamlText, string sourceLabel)
    {
        UnityPluginsManifest manifest;
        try
        {
            manifest = YamlDeserializer.Deserialize<UnityPluginsManifest?>(yamlText) ?? new UnityPluginsManifest();
        }
        catch (YamlException ex)
        {
            throw new ConfigUsageException($"Invalid plugins manifest in '{sourceLabel}': {ex.Message}", ex);
        }

        manifest.Plugins ??= [];
        ValidateManifest(manifest, sourceLabel);
        return manifest;
    }

    public async Task<UnityPluginFetchResult> FetchAsync(
        string manifestPath,
        string installRoot,
        CancellationToken cancellationToken = default)
    {
        var fullManifest = Path.GetFullPath(manifestPath);
        if (!File.Exists(fullManifest))
            throw new ConfigUsageException($"Plugins manifest not found: '{fullManifest}'.");

        var fullInstallRoot = PathSafety.NormalizeDirectoryPath(installRoot);
        var manifest = ParseManifest(await File.ReadAllTextAsync(fullManifest, cancellationToken), fullManifest);
        var plugins = manifest.Plugins ?? [];
        var results = new List<UnityPluginFetchItemResult>(plugins.Count);

        if (plugins.Count == 0)
        {
            _logger.LogInformation("No external Unity plugins configured in {ManifestPath}.", fullManifest);
            return new UnityPluginFetchResult(fullManifest, fullInstallRoot, results);
        }

        var tempParent = Path.GetDirectoryName(fullInstallRoot) ?? fullInstallRoot;
        Directory.CreateDirectory(tempParent);

        foreach (var plugin in plugins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pluginDir = Path.Combine(fullInstallRoot, plugin.Name);

            if (await TryVerifyInstalledAsync(plugin, pluginDir, cancellationToken) is { } existingCount)
            {
                _logger.LogInformation("{Name} {Version}: already installed and verified in {PluginDir}", plugin.Name, plugin.Version, pluginDir);
                results.Add(new UnityPluginFetchItemResult(plugin.Name, plugin.Version, "cached", pluginDir, existingCount));
                continue;
            }

            var tempRoot = Path.Combine(tempParent, $".fetch.{plugin.Name}.{Guid.NewGuid():N}");
            var stageDir = Path.Combine(tempRoot, "stage");
            Directory.CreateDirectory(stageDir);

            try
            {
                await StagePluginAsync(plugin, tempRoot, stageDir, cancellationToken);

                var fileCount = HasRichSources(plugin)
                    ? await WritePluginStampAsync(plugin, stageDir, cancellationToken)
                    : plugin.Files?.Count ?? 0;

                Directory.CreateDirectory(fullInstallRoot);
                ReplaceDirectorySafely(stageDir, pluginDir, Path.Combine(tempRoot, "backup"));

                _logger.LogInformation("Installed {Name} {Version} in {PluginDir}", plugin.Name, plugin.Version, pluginDir);
                results.Add(new UnityPluginFetchItemResult(plugin.Name, plugin.Version, "installed", pluginDir, fileCount));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    try
                    {
                        Directory.Delete(tempRoot, recursive: true);
                    }
                    catch (IOException)
                    {
                        // Best-effort temp cleanup.
                    }
                }
            }
        }

        return new UnityPluginFetchResult(fullManifest, fullInstallRoot, results);
    }

    private async Task StagePluginAsync(
        UnityPluginSpec plugin,
        string tempRoot,
        string stageDir,
        CancellationToken cancellationToken)
    {
        foreach (var file in plugin.Files ?? [])
        {
            _logger.LogInformation("Downloading {Name} {Version} ({Dest})...", plugin.Name, plugin.Version, file.Dest);
            var staged = Path.Combine(stageDir, file.Dest.Replace('/', Path.DirectorySeparatorChar));
            var actual = await DownloadFileWithRetryAsync(file.Url, staged, cancellationToken);
            if (!string.Equals(actual, file.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"SHA-256 mismatch for {plugin.Name}/{file.Dest}: expected {file.Sha256}, got {actual}.");
        }

        var archives = plugin.Archives ?? [];
        for (var idx = 0; idx < archives.Count; idx++)
        {
            var archive = archives[idx];
            _logger.LogInformation("Downloading archive for {Name} {Version} ({Url})...", plugin.Name, plugin.Version, archive.Url);
            var archivePath = Path.Combine(tempRoot, $"archive-{idx}.zip");
            var actual = await DownloadFileWithRetryAsync(archive.Url, archivePath, cancellationToken);
            if (!string.Equals(actual, archive.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"SHA-256 mismatch for {plugin.Name} archive[{idx}]: expected {archive.Sha256}, got {actual}.");

            ExtractZipMappings(archivePath, stageDir, archive.Extract ?? []);
        }

        if (plugin.Git is not null)
        {
            _logger.LogInformation("Fetching pinned Git repo for {Name} {Version} ({Commit})...", plugin.Name, plugin.Version, plugin.Git.Commit[..10]);
            var repoDir = Path.Combine(tempRoot, "git-repo");
            Directory.CreateDirectory(repoDir);
            await RunGitAsync(["init", "-q"], repoDir, cancellationToken);
            await RunGitAsync(["remote", "add", "origin", plugin.Git.Url], repoDir, cancellationToken);
            await RunGitAsync(["fetch", "--depth", "1", "origin", plugin.Git.Commit], repoDir, cancellationToken);
            await RunGitAsync(["checkout", "-q", "FETCH_HEAD"], repoDir, cancellationToken);

            foreach (var mapping in plugin.Git.Paths ?? [])
            {
                var srcPath = Path.Combine(repoDir, mapping.From.Replace('/', Path.DirectorySeparatorChar));
                var destPath = string.IsNullOrEmpty(mapping.To)
                    ? stageDir
                    : Path.Combine(stageDir, mapping.To.Replace('/', Path.DirectorySeparatorChar));
                CopyFileOrTree(srcPath, destPath, stageDir);
            }
        }
    }

    private static void ReplaceDirectorySafely(string stageDir, string pluginDir, string backupDir)
    {
        var hadExisting = Directory.Exists(pluginDir);
        if (hadExisting)
            Directory.Move(pluginDir, backupDir);

        try
        {
            Directory.Move(stageDir, pluginDir);
        }
        catch
        {
            if (hadExisting && Directory.Exists(backupDir) && !Directory.Exists(pluginDir))
                Directory.Move(backupDir, pluginDir);
            throw;
        }
    }

    private static bool HasRichSources(UnityPluginSpec plugin) =>
        (plugin.Archives?.Count ?? 0) > 0 || plugin.Git is not null;

    private static void ValidateManifest(UnityPluginsManifest manifest, string sourceLabel)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in manifest.Plugins ?? [])
        {
            plugin.Name = plugin.Name.Trim();
            plugin.Version = plugin.Version.Trim();
            if (string.IsNullOrEmpty(plugin.Name) || !seenNames.Add(plugin.Name))
                throw new ConfigUsageException($"Invalid or duplicate plugin name '{plugin.Name}' in '{sourceLabel}'.");
            if (string.IsNullOrEmpty(plugin.Version))
                throw new ConfigUsageException($"Plugin '{plugin.Name}' must specify a non-empty version.");

            var hasSources = plugin.Files is { Count: > 0 } || plugin.Archives is { Count: > 0 } || plugin.Git is not null;
            if (!hasSources)
                throw new ConfigUsageException($"Plugin '{plugin.Name}' must declare at least one of 'files', 'archives', or 'git'.");

            foreach (var file in plugin.Files ?? [])
            {
                file.Url = file.Url.Trim();
                file.Sha256 = file.Sha256.Trim().ToLowerInvariant();
                file.Dest = file.Dest.Trim();
            }

            foreach (var archive in plugin.Archives ?? [])
            {
                archive.Url = archive.Url.Trim();
                archive.Sha256 = archive.Sha256.Trim().ToLowerInvariant();
                archive.Extract ??= [];
                if (archive.Extract.Count == 0)
                    throw new ConfigUsageException($"Plugin '{plugin.Name}' archive must declare at least one extract mapping.");

                foreach (var mapping in archive.Extract)
                {
                    mapping.From = mapping.From.Trim();
                    mapping.To = mapping.To.Trim();
                }
            }

            if (plugin.Git is not null)
            {
                plugin.Git.Url = plugin.Git.Url.Trim();
                plugin.Git.Commit = plugin.Git.Commit.Trim();
                plugin.Git.Paths ??= [];
                if (!GitCommitRegex().IsMatch(plugin.Git.Commit))
                    throw new ConfigUsageException($"Plugin '{plugin.Name}' git commit must be a pinned 40-char lowercase hex SHA, got '{plugin.Git.Commit}'.");
                if (plugin.Git.Paths.Count == 0)
                    throw new ConfigUsageException($"Plugin '{plugin.Name}' git source must declare at least one path mapping.");

                foreach (var mapping in plugin.Git.Paths)
                {
                    mapping.From = mapping.From.Trim();
                    mapping.To = mapping.To.Trim();
                }
            }
        }
    }

    private static string ComputeSpecHash(UnityPluginSpec plugin)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            plugin.Name,
            plugin.Version,
            Files = plugin.Files ?? [],
            Archives = plugin.Archives ?? [],
            plugin.Git,
        }, CanonicalJsonOptions);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    private async Task<string> DownloadFileWithRetryAsync(
        string url,
        string destPath,
        CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        const int maxAttempts = 3;
        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {url}", null, response.StatusCode);

                await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var fileStream = File.Create(destPath);

                var buffer = new byte[81_920];
                int read;
                while ((read = await netStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                return Convert.ToHexStringLower(hasher.GetCurrentHash());
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } code && (int)code is >= 400 and < 500 &&
                                                  code is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests))
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
                if (attempt < maxAttempts)
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
            }
        }

        throw lastError!;
    }

    private static void ExtractZipMappings(
        string archivePath,
        string stageDir,
        List<PluginExtractMapping> mappings)
    {
        using var zip = ZipFile.OpenRead(archivePath);

        foreach (var mapping in mappings)
        {
            var src = mapping.From.TrimEnd('/');
            var dst = mapping.To.TrimEnd('/');
            var matched = 0;

            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                    continue;

                var member = entry.FullName.Replace('\\', '/');
                while (member.StartsWith("./", StringComparison.Ordinal))
                    member = member[2..];

                string relOut;
                if (string.Equals(member, src, StringComparison.Ordinal))
                {
                    relOut = string.IsNullOrEmpty(dst) ? Path.GetFileName(member) : dst;
                }
                else if (member.StartsWith(src + "/", StringComparison.Ordinal))
                {
                    var tail = member[(src.Length + 1)..];
                    relOut = string.IsNullOrEmpty(dst) ? tail : $"{dst}/{tail}";
                }
                else
                {
                    continue;
                }

                var target = Path.Combine(stageDir, relOut.Replace('/', Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                using var sourceStream = entry.Open();
                using var destStream = File.Create(target);
                sourceStream.CopyTo(destStream);
                matched++;
            }

            if (matched == 0)
                throw new InvalidDataException($"Archive mapping 'from: {src}' matched 0 files in '{Path.GetFileName(archivePath)}'.");
        }
    }

    private static async Task RunGitAsync(string[] args, string workingDir, CancellationToken cancellationToken)
    {
        var result = await Cli.Wrap("git")
            .WithArguments(args)
            .WithWorkingDirectory(workingDir)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(cancellationToken);

        if (result.ExitCode != 0)
        {
            var detail = result.StandardError.Trim();
            if (string.IsNullOrEmpty(detail))
                detail = result.StandardOutput.Trim();
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed (exit {result.ExitCode}): {(string.IsNullOrEmpty(detail) ? "(no output)" : detail)}");
        }
    }

    private static void CopyFileOrTree(string srcPath, string destPath, string stagingRoot)
    {
        if (File.Exists(srcPath))
        {
            var resolvedDest = string.Equals(
                PathSafety.NormalizeDirectoryPath(destPath),
                PathSafety.NormalizeDirectoryPath(stagingRoot),
                StringComparison.Ordinal)
                ? Path.Combine(stagingRoot, Path.GetFileName(srcPath))
                : destPath;

            var parent = Path.GetDirectoryName(resolvedDest);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(srcPath, resolvedDest, overwrite: true);
            return;
        }

        if (!Directory.Exists(srcPath))
            throw new FileNotFoundException($"Fetched source path not found: '{srcPath}'.", srcPath);

        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(srcPath, "*", SearchOption.AllDirectories))
        {
            var rel = PathSafety.GetRelativeUnixPath(srcPath, file);
            if (rel == ".git" || rel.StartsWith(".git/", StringComparison.Ordinal) || rel.Contains("/.git/", StringComparison.Ordinal))
                continue;

            var outFile = Path.Combine(destPath, rel.Replace('/', Path.DirectorySeparatorChar));
            var parent = Path.GetDirectoryName(outFile);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, outFile, overwrite: true);
            copied++;
        }

        if (copied == 0)
            throw new InvalidDataException($"No files found under fetched directory: '{srcPath}'.");
    }

    private static async Task<int?> TryVerifyInstalledAsync(
        UnityPluginSpec plugin,
        string pluginDir,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(pluginDir))
            return null;

        try
        {
            if (!HasRichSources(plugin) && plugin.Files is not null)
            {
                foreach (var file in plugin.Files)
                {
                    var target = Path.Combine(pluginDir, file.Dest.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(target))
                        return null;
                    if (!string.Equals(await ComputeFileSha256Async(target, cancellationToken), file.Sha256, StringComparison.Ordinal))
                        return null;
                }

                return plugin.Files.Count;
            }

            var stampPath = Path.Combine(pluginDir, StampFileName);
            if (!File.Exists(stampPath))
                return null;

            var stamp = JsonSerializer.Deserialize<PluginStamp>(
                await File.ReadAllTextAsync(stampPath, cancellationToken),
                StampJsonOptions);
            if (stamp is null || stamp.SchemaVersion != 1 || stamp.Files.Count == 0)
                return null;
            if (!string.Equals(stamp.SpecSha256, ComputeSpecHash(plugin), StringComparison.Ordinal))
                return null;

            foreach (var (relPath, expectedHash) in stamp.Files)
            {
                var target = Path.Combine(pluginDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(target))
                    return null;
                if (!string.Equals(await ComputeFileSha256Async(target, cancellationToken), expectedHash, StringComparison.Ordinal))
                    return null;
            }

            return stamp.Files.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<int> WritePluginStampAsync(
        UnityPluginSpec plugin,
        string stageDir,
        CancellationToken cancellationToken)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories))
        {
            var rel = PathSafety.GetRelativeUnixPath(stageDir, file);
            if (string.Equals(rel, StampFileName, StringComparison.Ordinal))
                continue;
            files[rel] = await ComputeFileSha256Async(file, cancellationToken);
        }

        var stamp = new PluginStamp
        {
            SchemaVersion = 1,
            SpecSha256 = ComputeSpecHash(plugin),
            Files = files,
        };
        var stampJson = JsonSerializer.Serialize(stamp, StampJsonOptions) + "\n";
        await File.WriteAllTextAsync(Path.Combine(stageDir, StampFileName), stampJson, FileOps.Utf8NoBom, cancellationToken);
        return files.Count;
    }
}
