using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Config;

namespace Sfm.Tools.Services.Unity.Plugins;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PluginFileEntry
{
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Dest { get; set; } = "";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PluginExtractMapping
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PluginArchiveEntry
{
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public List<PluginExtractMapping> Extract { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PluginGitSource
{
    public string Url { get; set; } = "";
    public string Commit { get; set; } = "";
    public List<PluginExtractMapping> Paths { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UnityPluginSpec
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Source { get; set; }
    public List<PluginFileEntry>? Files { get; set; }
    public List<PluginArchiveEntry>? Archives { get; set; }
    public PluginGitSource? Git { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UnityPluginsManifest
{
    public List<UnityPluginSpec> Plugins { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityPluginFetchItemResult(
    string Name,
    string Version,
    string Status,
    string InstallDir,
    int FileCount);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityPluginFetchResult(
    string ManifestPath,
    string InstallRoot,
    List<UnityPluginFetchItemResult> Plugins);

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

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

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

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]*$")]
    private static partial Regex PluginNameRegex();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256HexRegex();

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
        var root = YamlJsonConverter.ParseYamlObject(yamlText, sourceLabel);
        UnityPluginsManifest manifest;
        try
        {
            manifest = root.Deserialize<UnityPluginsManifest>(ManifestJsonOptions) ?? new UnityPluginsManifest();
        }
        catch (JsonException ex)
        {
            throw new ConfigUsageException($"Invalid plugins manifest in '{sourceLabel}': {ex.Message}", ex);
        }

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
        var yamlText = await File.ReadAllTextAsync(fullManifest, cancellationToken);
        var manifest = ParseManifest(yamlText, fullManifest);

        var results = new List<UnityPluginFetchItemResult>(manifest.Plugins.Count);
        if (manifest.Plugins.Count == 0)
        {
            _logger.LogInformation("No external Unity plugins configured in {ManifestPath}.", fullManifest);
            return new UnityPluginFetchResult(fullManifest, fullInstallRoot, results);
        }

        var tempParent = Path.GetDirectoryName(fullInstallRoot) ?? fullInstallRoot;
        Directory.CreateDirectory(tempParent);

        foreach (var plugin in manifest.Plugins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pluginDir = PathSafety.ResolveWithin(fullInstallRoot, plugin.Name);

            var cachedCount = await TryVerifyInstalledAsync(plugin, pluginDir, cancellationToken);
            if (cachedCount is { } existingCount)
            {
                _logger.LogInformation(
                    "{Name} {Version}: already installed and verified in {PluginDir}",
                    plugin.Name,
                    plugin.Version,
                    pluginDir);
                results.Add(new UnityPluginFetchItemResult(plugin.Name, plugin.Version, "cached", pluginDir, existingCount));
                continue;
            }

            var tempRoot = Path.Combine(tempParent, $".fetch.{plugin.Name}.{Guid.NewGuid():N}");
            var stageDir = Path.Combine(tempRoot, "stage");
            Directory.CreateDirectory(stageDir);

            try
            {
                foreach (var file in plugin.Files ?? [])
                {
                    _logger.LogInformation("Downloading {Name} {Version} ({Dest})...", plugin.Name, plugin.Version, file.Dest);
                    var bytes = await DownloadWithRetryAsync(file.Url, cancellationToken);
                    var actual = ComputeSha256Hex(bytes);
                    if (!string.Equals(actual, file.Sha256, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 mismatch for {plugin.Name}/{file.Dest}: expected {file.Sha256}, got {actual}.");
                    }

                    var staged = PathSafety.ResolveWithin(stageDir, file.Dest, checkSymlinks: true);
                    var parent = Path.GetDirectoryName(staged);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    await File.WriteAllBytesAsync(staged, bytes, cancellationToken);
                }

                var archives = plugin.Archives ?? [];
                for (var idx = 0; idx < archives.Count; idx++)
                {
                    var archive = archives[idx];
                    _logger.LogInformation("Downloading archive for {Name} {Version} ({Url})...", plugin.Name, plugin.Version, archive.Url);
                    var bytes = await DownloadWithRetryAsync(archive.Url, cancellationToken);
                    var actual = ComputeSha256Hex(bytes);
                    if (!string.Equals(actual, archive.Sha256, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 mismatch for {plugin.Name} archive[{idx}]: expected {archive.Sha256}, got {actual}.");
                    }

                    var archivePath = Path.Combine(tempRoot, $"archive-{idx}.zip");
                    await File.WriteAllBytesAsync(archivePath, bytes, cancellationToken);
                    ExtractZipMappings(archivePath, stageDir, archive.Extract);
                }

                if (plugin.Git is not null)
                {
                    _logger.LogInformation(
                        "Fetching pinned Git repo for {Name} {Version} ({Commit})...",
                        plugin.Name,
                        plugin.Version,
                        plugin.Git.Commit[..10]);
                    var repoDir = Path.Combine(tempRoot, "git-repo");
                    Directory.CreateDirectory(repoDir);
                    await RunGitAsync(["init", "-q"], repoDir, cancellationToken);
                    await RunGitAsync(["remote", "add", "origin", plugin.Git.Url], repoDir, cancellationToken);
                    await RunGitAsync(["fetch", "--depth", "1", "origin", plugin.Git.Commit], repoDir, cancellationToken);
                    await RunGitAsync(["checkout", "-q", "FETCH_HEAD"], repoDir, cancellationToken);

                    foreach (var mapping in plugin.Git.Paths)
                    {
                        var srcPath = PathSafety.ResolveWithin(repoDir, mapping.From, checkSymlinks: true);
                        var destPath = string.IsNullOrEmpty(mapping.To)
                            ? stageDir
                            : PathSafety.ResolveWithin(stageDir, mapping.To, checkSymlinks: true);
                        CopyFileOrTree(srcPath, destPath, stageDir);
                    }
                }

                var fileCount = HasRichSources(plugin)
                    ? await WritePluginStampAsync(plugin, stageDir, cancellationToken)
                    : plugin.Files?.Count ?? 0;

                Directory.CreateDirectory(fullInstallRoot);
                if (Directory.Exists(pluginDir))
                    Directory.Delete(pluginDir, recursive: true);
                Directory.Move(stageDir, pluginDir);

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
                    catch
                    {
                        // Best-effort temp cleanup.
                    }
                }
            }
        }

        return new UnityPluginFetchResult(fullManifest, fullInstallRoot, results);
    }

    private static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool HasRichSources(UnityPluginSpec plugin) =>
        (plugin.Archives?.Count ?? 0) > 0 || plugin.Git is not null;

    private static void ValidateManifest(UnityPluginsManifest manifest, string sourceLabel)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in manifest.Plugins)
        {
            plugin.Name = plugin.Name.Trim();
            plugin.Version = plugin.Version.Trim();
            if (!PluginNameRegex().IsMatch(plugin.Name))
            {
                throw new ConfigUsageException(
                    $"Invalid plugin name '{plugin.Name}' in '{sourceLabel}' (expected [a-z0-9][a-z0-9._-]*).");
            }

            if (!seenNames.Add(plugin.Name))
                throw new ConfigUsageException($"Duplicate plugin name '{plugin.Name}' in '{sourceLabel}'.");

            if (string.IsNullOrEmpty(plugin.Version))
                throw new ConfigUsageException($"Plugin '{plugin.Name}' must specify a non-empty version.");

            if (plugin.Source is not null)
            {
                plugin.Source = plugin.Source.Trim();
                if (string.IsNullOrEmpty(plugin.Source))
                    throw new ConfigUsageException($"Plugin '{plugin.Name}' source cannot be empty.");
            }

            var hasFiles = plugin.Files is { Count: > 0 };
            var hasArchives = plugin.Archives is { Count: > 0 };
            var hasGit = plugin.Git is not null;
            if (!hasFiles && !hasArchives && !hasGit)
            {
                throw new ConfigUsageException(
                    $"Plugin '{plugin.Name}' must declare at least one of 'files', 'archives', or 'git'.");
            }

            foreach (var file in plugin.Files ?? [])
            {
                file.Url = ValidateHttpUrl(file.Url, $"plugin '{plugin.Name}' file url");
                file.Sha256 = ValidateSha256(file.Sha256, $"plugin '{plugin.Name}' file sha256");
                file.Dest = ValidateRelativePath(file.Dest, $"plugin '{plugin.Name}' file dest", allowEmpty: false);
            }

            foreach (var archive in plugin.Archives ?? [])
            {
                archive.Url = ValidateHttpUrl(archive.Url, $"plugin '{plugin.Name}' archive url");
                archive.Sha256 = ValidateSha256(archive.Sha256, $"plugin '{plugin.Name}' archive sha256");
                if (archive.Extract.Count == 0)
                    throw new ConfigUsageException($"Plugin '{plugin.Name}' archive must declare at least one extract mapping.");

                foreach (var mapping in archive.Extract)
                {
                    mapping.From = ValidateRelativePath(mapping.From, $"plugin '{plugin.Name}' archive extract.from", allowEmpty: false);
                    mapping.To = ValidateRelativePath(mapping.To, $"plugin '{plugin.Name}' archive extract.to", allowEmpty: true);
                }
            }

            if (plugin.Git is not null)
            {
                plugin.Git.Url = ValidateGitUrl(plugin.Git.Url, $"plugin '{plugin.Name}' git url");
                plugin.Git.Commit = plugin.Git.Commit.Trim();
                if (!GitCommitRegex().IsMatch(plugin.Git.Commit))
                {
                    throw new ConfigUsageException(
                        $"Plugin '{plugin.Name}' git commit must be a pinned 40-char lowercase hex SHA, got '{plugin.Git.Commit}'.");
                }

                if (plugin.Git.Paths.Count == 0)
                    throw new ConfigUsageException($"Plugin '{plugin.Name}' git source must declare at least one path mapping.");

                foreach (var mapping in plugin.Git.Paths)
                {
                    mapping.From = ValidateRelativePath(mapping.From, $"plugin '{plugin.Name}' git paths.from", allowEmpty: false);
                    mapping.To = ValidateRelativePath(mapping.To, $"plugin '{plugin.Name}' git paths.to", allowEmpty: true);
                }
            }
        }
    }

    private static string ValidateHttpUrl(string raw, string label)
    {
        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ConfigUsageException($"Expected an http(s):// URL for {label}, got '{raw}'.");
        }

        return trimmed;
    }

    private static string ValidateGitUrl(string raw, string label)
    {
        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeFile))
        {
            throw new ConfigUsageException($"Expected an http(s):// or file:// URL for {label}, got '{raw}'.");
        }

        return trimmed;
    }

    private static string ValidateSha256(string raw, string label)
    {
        var trimmed = raw.Trim();
        if (!Sha256HexRegex().IsMatch(trimmed))
            throw new ConfigUsageException($"Expected lowercase 64-char SHA-256 hex for {label}, got '{raw}'.");
        return trimmed;
    }

    private static string ValidateRelativePath(string raw, string label, bool allowEmpty)
    {
        var trimmed = raw.Trim();
        if (allowEmpty && trimmed.Length == 0)
            return "";
        if (trimmed.Contains('\\', StringComparison.Ordinal))
            throw new ConfigUsageException($"Expected forward-slash relative path for {label}, got '{raw}'.");

        try
        {
            return PathSafety.NormalizeRelativePath(trimmed);
        }
        catch (InvalidDataException ex)
        {
            throw new ConfigUsageException($"Invalid relative path for {label}: {ex.Message}", ex);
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
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(canonical));
    }

    private async Task<byte[]> DownloadWithRetryAsync(string url, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var response = await _httpClient.GetAsync(url, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {url}");
                }

                return await response.Content.ReadAsByteArrayAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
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

        foreach (var entry in zip.Entries)
        {
            if (!IsSafeArchiveMember(entry.FullName))
                throw new InvalidDataException($"Refusing unsafe archive member path: '{entry.FullName}'.");
            if (IsZipSymlink(entry))
                throw new InvalidDataException($"Refusing symlink archive member: '{entry.FullName}'.");
        }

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

                var target = PathSafety.ResolveWithin(stageDir, relOut, checkSymlinks: true);
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                using var sourceStream = entry.Open();
                using var destStream = File.Create(target);
                sourceStream.CopyTo(destStream);
                matched++;
            }

            if (matched == 0)
            {
                throw new InvalidDataException(
                    $"Archive mapping 'from: {src}' matched 0 files in '{Path.GetFileName(archivePath)}'.");
            }
        }
    }

    private static bool IsSafeArchiveMember(string rawName)
    {
        if (string.IsNullOrEmpty(rawName) || rawName.Contains('\0'))
            return false;

        var norm = rawName.Replace('\\', '/');
        if (norm.StartsWith('/') || (norm.Length >= 2 && norm[1] == ':'))
            return false;

        foreach (var part in norm.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
                return false;
        }

        return true;
    }

    private static bool IsZipSymlink(ZipArchiveEntry entry)
    {
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixMode == 0xA000;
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
        if (PathSafety.IsSymbolicLink(srcPath))
            throw new InvalidDataException($"Refusing symlink in fetched source: '{srcPath}'.");

        if (File.Exists(srcPath))
        {
            var resolvedDest = string.Equals(
                PathSafety.NormalizeDirectoryPath(destPath),
                PathSafety.NormalizeDirectoryPath(stagingRoot),
                StringComparison.Ordinal)
                ? Path.Combine(stagingRoot, Path.GetFileName(srcPath))
                : destPath;

            if (!PathSafety.IsWithinRoot(stagingRoot, resolvedDest))
                throw new InvalidDataException($"Extracted destination escapes staging directory: '{resolvedDest}'.");
            PathSafety.EnsureNoSymlinks(stagingRoot, resolvedDest);

            var parent = Path.GetDirectoryName(resolvedDest);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(srcPath, resolvedDest, overwrite: true);
            return;
        }

        if (!Directory.Exists(srcPath))
            throw new FileNotFoundException($"Fetched source path not found: '{srcPath}'.", srcPath);

        var copied = 0;
        var stack = new Stack<string>();
        stack.Push(PathSafety.NormalizeDirectoryPath(srcPath));
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                if (PathSafety.IsSymbolicLink(subDir))
                    throw new InvalidDataException($"Refusing symlink inside fetched tree: '{subDir}'.");
                if (string.Equals(Path.GetFileName(subDir), ".git", StringComparison.Ordinal))
                    continue;
                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if (PathSafety.IsSymbolicLink(file))
                    throw new InvalidDataException($"Refusing symlink inside fetched tree: '{file}'.");

                var rel = PathSafety.GetRelativeUnixPath(srcPath, file);
                var outFile = PathSafety.ResolveWithin(destPath, rel, checkSymlinks: true);
                if (!PathSafety.IsWithinRoot(stagingRoot, outFile))
                    throw new InvalidDataException($"Extracted destination escapes staging directory: '{outFile}'.");

                var parent = Path.GetDirectoryName(outFile);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                File.Copy(file, outFile, overwrite: true);
                copied++;
            }
        }

        if (copied == 0)
            throw new InvalidDataException($"No files found under fetched directory: '{srcPath}'.");
    }

    private static async Task<int?> TryVerifyInstalledAsync(
        UnityPluginSpec plugin,
        string pluginDir,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(pluginDir) || PathSafety.IsSymbolicLink(pluginDir))
            return null;

        if (!HasRichSources(plugin) && plugin.Files is not null)
        {
            foreach (var file in plugin.Files)
            {
                try
                {
                    var target = PathSafety.ResolveWithin(pluginDir, file.Dest, checkSymlinks: true);
                    if (!File.Exists(target))
                        return null;
                    var bytes = await File.ReadAllBytesAsync(target, cancellationToken);
                    if (!string.Equals(ComputeSha256Hex(bytes), file.Sha256, StringComparison.Ordinal))
                        return null;
                }
                catch
                {
                    return null;
                }
            }

            return plugin.Files.Count;
        }

        try
        {
            var stampPath = Path.Combine(pluginDir, StampFileName);
            if (!File.Exists(stampPath) || PathSafety.IsSymbolicLink(stampPath))
                return null;

            var rawStamp = await File.ReadAllTextAsync(stampPath, cancellationToken);
            var stamp = JsonSerializer.Deserialize<PluginStamp>(rawStamp, StampJsonOptions);
            if (stamp is null || stamp.SchemaVersion != 1 || stamp.Files.Count == 0)
                return null;
            if (!string.Equals(stamp.SpecSha256, ComputeSpecHash(plugin), StringComparison.Ordinal))
                return null;

            foreach (var (relPath, expectedHash) in stamp.Files)
            {
                var target = PathSafety.ResolveWithin(pluginDir, relPath, checkSymlinks: true);
                if (!File.Exists(target))
                    return null;
                var bytes = await File.ReadAllBytesAsync(target, cancellationToken);
                if (!string.Equals(ComputeSha256Hex(bytes), expectedHash, StringComparison.Ordinal))
                    return null;
            }

            return stamp.Files.Count;
        }
        catch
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
            var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
            files[rel] = ComputeSha256Hex(bytes);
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
