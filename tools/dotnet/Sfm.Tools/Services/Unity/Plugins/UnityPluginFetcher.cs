using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;

namespace Sfm.Tools.Services.Unity.Plugins;

public sealed partial class UnityPluginFetcher(
    RepoConfigService configService,
    ILogger<UnityPluginFetcher> logger) : IDisposable
{
    private const string SpecStampFileName = ".sfm-spec-sha256";

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly RepoConfigService _configService = configService;
    private readonly ILogger<UnityPluginFetcher> _logger = logger;

    [GeneratedRegex(@"^[0-9a-f]{40}$")]
    private static partial Regex GitCommitRegex();

    public void Dispose() => _httpClient.Dispose();

    public async Task<UnityPluginFetchResult> FetchAsync(
        string? repoRootOrStartPath,
        string? installRoot,
        CancellationToken cancellationToken = default)
    {
        var config = _configService.Load(repoRootOrStartPath, new ConfigLoadOptions(Tool: "unity-plugins"));
        var manifest = config.Bind<UnityPluginsManifest>("unityPlugins");
        manifest.Plugins ??= [];
        ValidateManifest(manifest, "unityPlugins");

        var fullInstallRoot = PathSafety.NormalizeDirectoryPath(
            !string.IsNullOrWhiteSpace(installRoot)
                ? installRoot
                : Path.Combine(config.RepoRoot, "vendor", "unity-plugins", "install"));

        var plugins = manifest.Plugins;
        var results = new List<UnityPluginFetchItemResult>(plugins.Count);

        if (plugins.Count == 0)
        {
            _logger.LogInformation("No external Unity plugins configured under 'unityPlugins.plugins'.");
            return new UnityPluginFetchResult(fullInstallRoot, results);
        }

        var tempParent = Path.GetDirectoryName(fullInstallRoot) ?? fullInstallRoot;
        Directory.CreateDirectory(tempParent);

        foreach (var plugin in plugins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pluginDir = Path.Combine(fullInstallRoot, plugin.Name);

            if (TryVerifyInstalled(plugin, pluginDir, config.RepoRoot) is { } existingCount)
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
                await StagePluginAsync(plugin, config.RepoRoot, tempRoot, stageDir, cancellationToken);

                var fileCount = Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories).Count();
                await File.WriteAllTextAsync(
                    Path.Combine(stageDir, SpecStampFileName),
                    ComputeSpecHash(plugin, config.RepoRoot) + "\n",
                    FileOps.Utf8NoBom,
                    cancellationToken);

                Directory.CreateDirectory(fullInstallRoot);
                if (Directory.Exists(pluginDir))
                    Directory.Delete(pluginDir, recursive: true);
                Directory.Move(stageDir, pluginDir);

                _logger.LogInformation("Installed {Name} {Version} in {PluginDir}", plugin.Name, plugin.Version, pluginDir);
                results.Add(new UnityPluginFetchItemResult(plugin.Name, plugin.Version, "installed", pluginDir, fileCount));
            }
            finally
            {
                FileOps.TryDeleteDirectory(tempRoot);
            }
        }

        return new UnityPluginFetchResult(fullInstallRoot, results);
    }

    private async Task StagePluginAsync(
        UnityPluginSpec plugin,
        string repoRoot,
        string tempRoot,
        string stageDir,
        CancellationToken cancellationToken)
    {
        foreach (var file in plugin.Files ?? [])
        {
            _logger.LogInformation("Downloading {Name} {Version} ({Dest})...", plugin.Name, plugin.Version, file.Dest);
            var staged = Path.Combine(stageDir, file.Dest.Replace('/', Path.DirectorySeparatorChar));
            var actual = await DownloadFileAsync(file.Url, staged, cancellationToken);
            if (!string.Equals(actual, file.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"SHA-256 mismatch for {plugin.Name}/{file.Dest}: expected {file.Sha256}, got {actual}.");
        }

        var archives = plugin.Archives ?? [];
        for (var idx = 0; idx < archives.Count; idx++)
        {
            var archive = archives[idx];
            _logger.LogInformation("Downloading archive for {Name} {Version} ({Url})...", plugin.Name, plugin.Version, archive.Url);
            var archivePath = Path.Combine(tempRoot, $"archive-{idx}.bin");
            var actual = await DownloadFileAsync(archive.Url, archivePath, cancellationToken);
            if (!string.Equals(actual, archive.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"SHA-256 mismatch for {plugin.Name} archive[{idx}]: expected {archive.Sha256}, got {actual}.");

            ExtractArchiveMappings(archivePath, archive.Url, stageDir, archive.Extract ?? []);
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

        var patches = plugin.Patches ?? [];
        if (patches.Count > 0)
        {
            await RunGitAsync(["init", "-q"], stageDir, cancellationToken);
            try
            {
                foreach (var relPatch in patches)
                {
                    var patchPath = ResolvePatchPath(repoRoot, relPatch);
                    _logger.LogInformation("Applying patch {Patch} to {Name}...", relPatch, plugin.Name);
                    await RunGitAsync(["apply", "--whitespace=nowarn", "--ignore-whitespace", patchPath], stageDir, cancellationToken);
                }
            }
            finally
            {
                FileOps.TryDeleteDirectory(Path.Combine(stageDir, ".git"));
            }
        }
    }

    private static void ValidateManifest(UnityPluginsManifest manifest, string sourceLabel)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in manifest.Plugins ?? [])
        {
            plugin.Name = plugin.Name.Trim();
            plugin.Version = plugin.Version.Trim();
            if (string.IsNullOrEmpty(plugin.Name) || !seenNames.Add(plugin.Name))
                throw new ConfigUsageException($"Invalid or duplicate plugin name '{plugin.Name}' in '{sourceLabel}'.");

            foreach (var file in plugin.Files ?? [])
                file.Sha256 = file.Sha256.Trim().ToLowerInvariant();
            foreach (var archive in plugin.Archives ?? [])
                archive.Sha256 = archive.Sha256.Trim().ToLowerInvariant();

            if (plugin.Git is not null)
            {
                plugin.Git.Commit = plugin.Git.Commit.Trim();
                if (!GitCommitRegex().IsMatch(plugin.Git.Commit))
                    throw new ConfigUsageException($"Plugin '{plugin.Name}' git commit must be a pinned 40-char lowercase hex SHA, got '{plugin.Git.Commit}'.");
            }
        }
    }

    private static string ResolvePatchPath(string repoRoot, string rawPatchPath)
    {
        var fullPath = Path.IsPathRooted(rawPatchPath)
            ? Path.GetFullPath(rawPatchPath)
            : Path.GetFullPath(Path.Combine(repoRoot, rawPatchPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Plugin patch file not found: '{fullPath}'.", fullPath);
        return fullPath;
    }

    private static string ComputeSpecHash(UnityPluginSpec plugin, string repoRoot)
    {
        var patchHashes = (plugin.Patches ?? [])
            .Select(p =>
            {
                var full = ResolvePatchPath(repoRoot, p);
                return new { Path = p, Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(full))) };
            })
            .ToList();

        var canonical = JsonSerializer.Serialize(new
        {
            plugin.Name,
            plugin.Version,
            Files = plugin.Files ?? [],
            Archives = plugin.Archives ?? [],
            plugin.Git,
            Patches = patchHashes,
        }, CanonicalJsonOptions);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private async Task<string> DownloadFileAsync(string url, string destPath, CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using (var netStream = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var fileStream = File.Create(destPath))
            await netStream.CopyToAsync(fileStream, cancellationToken);

        await using var verifyStream = File.OpenRead(destPath);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(verifyStream, cancellationToken));
    }

    private static void ExtractArchiveMappings(
        string archivePath,
        string archiveUrl,
        string stageDir,
        List<PluginExtractMapping> mappings)
    {
        if (IsGzipFile(archivePath) ||
            archiveUrl.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
            archiveUrl.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            ExtractTarGzMappings(archivePath, stageDir, mappings);
            return;
        }

        ExtractZipMappings(archivePath, stageDir, mappings);
    }

    private static bool IsGzipFile(string path)
    {
        Span<byte> header = stackalloc byte[2];
        using var fs = File.OpenRead(path);
        return fs.Read(header) == 2 && header[0] == 0x1F && header[1] == 0x8B;
    }

    private static void ExtractTarGzMappings(
        string archivePath,
        string stageDir,
        List<PluginExtractMapping> mappings)
    {
        var matchedCounts = new int[mappings.Count];

        using var fileStream = File.OpenRead(archivePath);
        using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var tarReader = new TarReader(gzipStream);

        while (tarReader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;

            var member = entry.Name.Replace('\\', '/');
            while (member.StartsWith("./", StringComparison.Ordinal))
                member = member[2..];

            List<string>? targets = null;
            for (var i = 0; i < mappings.Count; i++)
            {
                if (TryMapArchiveMember(member, mappings[i], out var relOut))
                {
                    targets ??= [];
                    targets.Add(relOut);
                    matchedCounts[i]++;
                }
            }

            if (targets is null || entry.DataStream is null)
                continue;

            using var buffer = new MemoryStream();
            entry.DataStream.CopyTo(buffer);
            var bytes = buffer.ToArray();

            foreach (var relOut in targets)
            {
                var target = Path.Combine(stageDir, relOut.Replace('/', Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                File.WriteAllBytes(target, bytes);
            }
        }

        for (var i = 0; i < mappings.Count; i++)
        {
            if (matchedCounts[i] == 0)
            {
                throw new InvalidDataException(
                    $"Archive mapping 'from: {mappings[i].From.TrimEnd('/')}' matched 0 files in '{Path.GetFileName(archivePath)}'.");
            }
        }
    }

    private static bool TryMapArchiveMember(string member, PluginExtractMapping mapping, out string relOut)
    {
        var src = mapping.From.TrimEnd('/');
        var dst = mapping.To.TrimEnd('/');

        if (string.Equals(member, src, StringComparison.Ordinal))
        {
            relOut = string.IsNullOrEmpty(dst) ? Path.GetFileName(member) : dst;
            return true;
        }

        if (member.StartsWith(src + "/", StringComparison.Ordinal))
        {
            var tail = member[(src.Length + 1)..];
            relOut = string.IsNullOrEmpty(dst) ? tail : $"{dst}/{tail}";
            return true;
        }

        relOut = "";
        return false;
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
            var matched = 0;

            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                    continue;

                var member = entry.FullName.Replace('\\', '/');
                while (member.StartsWith("./", StringComparison.Ordinal))
                    member = member[2..];

                if (!TryMapArchiveMember(member, mapping, out var relOut))
                    continue;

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

    private static int? TryVerifyInstalled(UnityPluginSpec plugin, string pluginDir, string repoRoot)
    {
        var stampPath = Path.Combine(pluginDir, SpecStampFileName);
        if (!File.Exists(stampPath))
            return null;

        try
        {
            if (!string.Equals(File.ReadAllText(stampPath).Trim(), ComputeSpecHash(plugin, repoRoot), StringComparison.Ordinal))
                return null;

            var count = Directory.EnumerateFiles(pluginDir, "*", SearchOption.AllDirectories)
                .Count(f => !string.Equals(f, stampPath, StringComparison.Ordinal));
            return count > 0 ? count : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
