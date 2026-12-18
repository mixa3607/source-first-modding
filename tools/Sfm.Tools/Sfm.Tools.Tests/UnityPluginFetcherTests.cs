using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity.Plugins;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityPluginFetcherTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("sfm-unity-plugins-test-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void ParseManifest_AcceptsUnquotedVersionAndRejectsFloatingGitRefsAndUnknownFields()
    {
        using var fetcher = new UnityPluginFetcher(NullLogger<UnityPluginFetcher>.Instance);

        var numericVersion = """
            plugins:
              - name: demo
                version: 1.0
                files:
                  - url: https://example.com/a.dll
                    sha256: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                    dest: a.dll
            """;
        var parsed = fetcher.ParseManifest(numericVersion, "numeric.yaml");
        Assert.NotNull(parsed.Plugins);
        Assert.Equal("1.0", Assert.Single(parsed.Plugins).Version);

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
    public async Task FetchAsync_ExtractsVerifiedArchiveWithDotSlashAndPinnedGitIdempotently()
    {
        var ct = TestContext.Current.CancellationToken;
        var goodZipBytes = CreateZipBytes(
            ("./lib/net45/DemoLib.dll", "FAKE-DLL-BYTES"),
            ("content/Scripts/Helper.cs", "public class Helper {}"),
            ("content/Scripts/Sub/Util.cs", "public class Util {}"));
        var goodZipHash = Convert.ToHexStringLower(SHA256.HashData(goodZipBytes));

        var gitOrigin = Path.Combine(_tempDir, "origin-repo");
        Directory.CreateDirectory(Path.Combine(gitOrigin, "Assets", "ColorPicker"));
        await File.WriteAllTextAsync(Path.Combine(gitOrigin, "Assets", "ColorPicker", "Picker.cs"), "public class Picker {}", ct);
        await RunGitAsync(["init", "-q"], gitOrigin, ct);
        await RunGitAsync(["config", "user.email", "test@example.com"], gitOrigin, ct);
        await RunGitAsync(["config", "user.name", "Test"], gitOrigin, ct);
        await RunGitAsync(["add", "."], gitOrigin, ct);
        await RunGitAsync(["commit", "-q", "-m", "init"], gitOrigin, ct);
        var commitSha = (await RunGitAsync(["rev-parse", "HEAD"], gitOrigin, ct)).Trim();

        var port = GetFreePort();
        var requestCount = new int[1];
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serverTask = ServeArchiveAsync(listener, goodZipBytes, requestCount, ct);

        try
        {
            var vendorDir = Path.Combine(_tempDir, "vendor");
            var installRoot = Path.Combine(vendorDir, "install");
            Directory.CreateDirectory(vendorDir);

            var manifestPath = Path.Combine(vendorDir, "plugins.yaml");
            await File.WriteAllTextAsync(manifestPath, $"""
                plugins:
                  - name: demo-nupkg
                    version: "1.0.0"
                    archives:
                      - url: http://127.0.0.1:{port}/good.nupkg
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
            Assert.Equal(1, Volatile.Read(ref requestCount[0]));

            var second = await fetcher.FetchAsync(manifestPath, installRoot, ct);
            Assert.All(second.Plugins, p => Assert.Equal("cached", p.Status));
            Assert.Equal(1, Volatile.Read(ref requestCount[0]));
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }

    private static Task ServeArchiveAsync(
        HttpListener listener,
        byte[] payload,
        int[] requestCount,
        CancellationToken ct) =>
        Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch
                {
                    break;
                }

                if (ctx.Request.Url?.AbsolutePath == "/good.nupkg")
                {
                    Interlocked.Increment(ref requestCount[0]);
                    ctx.Response.ContentLength64 = payload.Length;
                    await ctx.Response.OutputStream.WriteAsync(payload);
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                }

                ctx.Response.Close();
            }
        }, ct);

    private static int GetFreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static byte[] CreateZipBytes(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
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
}
