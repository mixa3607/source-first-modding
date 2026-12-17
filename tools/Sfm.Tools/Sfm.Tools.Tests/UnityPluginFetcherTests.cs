using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Tools.Services.Config;
using Sfm.Tools.Services.Unity.Plugins;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityPluginFetcherTests : IDisposable
{
    private readonly string _tempDir;

    public UnityPluginFetcherTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sfm-unity-plugins-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void ParseManifest_RejectsFloatingGitRefsTraversalAndUnknownFields()
    {
        using var fetcher = new UnityPluginFetcher(NullLogger<UnityPluginFetcher>.Instance);

        var floatingGit = """
            plugins:
              - name: bad-git
                version: "1.0.0"
                git:
                  url: https://example.com/repo.git
                  commit: main
                  paths:
                    - from: src
                      to: src
            """;
        Assert.Throws<ConfigUsageException>(() => fetcher.ParseManifest(floatingGit, "floating.yaml"));

        var traversalArchive = $$"""
            plugins:
              - name: bad-archive
                version: "1.0.0"
                archives:
                  - url: https://example.com/pkg.nupkg
                    sha256: "{{new string('a', 64)}}"
                    extract:
                      - from: lib/net45/Pkg.dll
                        to: ../escape.dll
            """;
        Assert.Throws<ConfigUsageException>(() => fetcher.ParseManifest(traversalArchive, "traversal.yaml"));

        var unknownField = """
            plugins:
              - name: bad-field
                version: "1.0.0"
                unknownKey: true
                files:
                  - url: https://example.com/a.dll
                    sha256: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                    dest: a.dll
            """;
        Assert.Throws<ConfigUsageException>(() => fetcher.ParseManifest(unknownField, "unknown.yaml"));
    }

    [Fact]
    public async Task FetchAsync_ExtractsVerifiedArchiveAndPinnedGitIdempotentlyAndRejectsZipTraversalAndSymlinks()
    {
        var ct = TestContext.Current.CancellationToken;
        var goodZipBytes = CreateZipBytes(
            ("lib/net45/DemoLib.dll", "FAKE-DLL-BYTES", false),
            ("content/Scripts/Helper.cs", "public class Helper {}", false),
            ("content/Scripts/Sub/Util.cs", "public class Util {}", false));
        var goodZipHash = Convert.ToHexStringLower(SHA256.HashData(goodZipBytes));

        var evilZipBytes = CreateZipBytes(("../escape.txt", "pwned", false));
        var evilZipHash = Convert.ToHexStringLower(SHA256.HashData(evilZipBytes));

        var symlinkZipBytes = CreateZipBytes(("link.txt", "/etc/passwd", true));
        var symlinkZipHash = Convert.ToHexStringLower(SHA256.HashData(symlinkZipBytes));

        var gitOrigin = Path.Combine(_tempDir, "origin-repo");
        Directory.CreateDirectory(Path.Combine(gitOrigin, "Assets", "ColorPicker"));
        await File.WriteAllTextAsync(Path.Combine(gitOrigin, "Assets", "ColorPicker", "Picker.cs"), "public class Picker {}", ct);
        await RunGitAsync(["init", "-q"], gitOrigin, ct);
        await RunGitAsync(["config", "user.email", "test@example.com"], gitOrigin, ct);
        await RunGitAsync(["config", "user.name", "Test"], gitOrigin, ct);
        await RunGitAsync(["add", "."], gitOrigin, ct);
        await RunGitAsync(["commit", "-q", "-m", "init"], gitOrigin, ct);
        var commitSha = (await RunGitAsync(["rev-parse", "HEAD"], gitOrigin, ct)).Trim();

        var routes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/good.nupkg"] = goodZipBytes,
            ["/evil.zip"] = evilZipBytes,
            ["/symlink.zip"] = symlinkZipBytes,
        };
        await using var server = new LoopbackFileServer(routes);

        var vendorDir = Path.Combine(_tempDir, "vendor");
        var installRoot = Path.Combine(vendorDir, "install");
        Directory.CreateDirectory(vendorDir);

        var manifestPath = Path.Combine(vendorDir, "plugins.yaml");
        await File.WriteAllTextAsync(manifestPath, $"""
            plugins:
              - name: demo-nupkg
                version: "1.0.0"
                archives:
                  - url: http://127.0.0.1:{server.Port}/good.nupkg
                    sha256: "{goodZipHash}"
                    extract:
                      - from: lib/net45/DemoLib.dll
                        to: DemoLib.dll
                      - from: content/Scripts
                        to: Scripts
              - name: demo-git
                version: "1.0.0"
                git:
                  url: "file://{gitOrigin}"
                  commit: "{commitSha}"
                  paths:
                    - from: Assets/ColorPicker
                      to: ColorPicker
                    - from: Assets/ColorPicker/Picker.cs
                      to: ""
            """, ct);

        using var fetcher = new UnityPluginFetcher(NullLogger<UnityPluginFetcher>.Instance);
        var first = await fetcher.FetchAsync(manifestPath, installRoot, ct);

        Assert.Equal(2, first.Plugins.Count);
        Assert.All(first.Plugins, p => Assert.Equal("installed", p.Status));
        Assert.Equal("FAKE-DLL-BYTES", await File.ReadAllTextAsync(Path.Combine(installRoot, "demo-nupkg", "DemoLib.dll"), ct));
        Assert.Equal("public class Util {}", await File.ReadAllTextAsync(Path.Combine(installRoot, "demo-nupkg", "Scripts", "Sub", "Util.cs"), ct));
        Assert.Equal("public class Picker {}", await File.ReadAllTextAsync(Path.Combine(installRoot, "demo-git", "ColorPicker", "Picker.cs"), ct));
        Assert.Equal("public class Picker {}", await File.ReadAllTextAsync(Path.Combine(installRoot, "demo-git", "Picker.cs"), ct));
        Assert.Equal(1, server.GetRequestCount("/good.nupkg"));

        var second = await fetcher.FetchAsync(manifestPath, installRoot, ct);
        Assert.All(second.Plugins, p => Assert.Equal("cached", p.Status));
        Assert.Equal(1, server.GetRequestCount("/good.nupkg"));

        var evilManifest = Path.Combine(vendorDir, "evil.yaml");
        await File.WriteAllTextAsync(evilManifest, $"""
            plugins:
              - name: evil-zip
                version: "1.0.0"
                archives:
                  - url: http://127.0.0.1:{server.Port}/evil.zip
                    sha256: "{evilZipHash}"
                    extract:
                      - from: escape.txt
                        to: escape.txt
            """, ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => fetcher.FetchAsync(evilManifest, installRoot, ct));
        Assert.False(Directory.Exists(Path.Combine(installRoot, "evil-zip")));

        var symlinkManifest = Path.Combine(vendorDir, "symlink.yaml");
        await File.WriteAllTextAsync(symlinkManifest, $"""
            plugins:
              - name: symlink-zip
                version: "1.0.0"
                archives:
                  - url: http://127.0.0.1:{server.Port}/symlink.zip
                    sha256: "{symlinkZipHash}"
                    extract:
                      - from: link.txt
                        to: link.txt
            """, ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => fetcher.FetchAsync(symlinkManifest, installRoot, ct));
        Assert.False(Directory.Exists(Path.Combine(installRoot, "symlink-zip")));
    }

    private static byte[] CreateZipBytes(params (string Name, string Content, bool IsSymlink)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content, isSymlink) in entries)
            {
                var entry = archive.CreateEntry(name);
                if (isSymlink)
                    entry.ExternalAttributes = 0xA1FF << 16;
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }

        return ms.ToArray();
    }

    private static async Task<string> RunGitAsync(string[] args, string workingDir, CancellationToken cancellationToken)
    {
        var result = await Cli.Wrap("git")
            .WithArguments(args)
            .WithWorkingDirectory(workingDir)
            .ExecuteBufferedAsync(cancellationToken);
        return result.StandardOutput;
    }

    private sealed class LoopbackFileServer : IAsyncDisposable
    {
        private readonly Dictionary<string, byte[]> _routes;
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public LoopbackFileServer(Dictionary<string, byte[]> routes)
        {
            _routes = routes;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public int GetRequestCount(string path)
        {
            lock (_counts)
                return _counts.GetValueOrDefault(path);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown.
            }
            catch (SocketException)
            {
                // Shutdown.
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                if (string.IsNullOrEmpty(requestLine))
                    return;

                while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
                {
                    // Drain request headers.
                }

                var parts = requestLine.Split(' ');
                var path = parts.Length >= 2 ? parts[1] : "/";
                if (_routes.TryGetValue(path, out var body))
                {
                    lock (_counts)
                        _counts[path] = _counts.GetValueOrDefault(path) + 1;

                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header);
                    await stream.WriteAsync(body);
                }
                else
                {
                    var header = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            await _loop;
            _cts.Dispose();
        }
    }
}
