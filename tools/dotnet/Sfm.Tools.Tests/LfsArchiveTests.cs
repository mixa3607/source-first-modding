using System.Formats.Tar;
using System.Security.Cryptography;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class LfsArchiveTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"sfm-lfs-test-{Guid.NewGuid():N}");

    public LfsArchiveTests()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, "game.yaml"), "");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task PackDiffUnpack_IsDeterministicAndIdempotent()
    {
        var sourceDir = Path.Combine(_tempRoot, "data", "out");
        Directory.CreateDirectory(Path.Combine(sourceDir, "sub"));
        File.WriteAllText(Path.Combine(sourceDir, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(sourceDir, "sub", "b.bin"), "world-123");

        WriteLfsConfig(
            """
            lfs:
              archives:
                - name: sample
                  archive: data/out.tar
                  source: data/out
            """);

        var pack1 = await RunToolAsync("lfs", "pack");
        Assert.Equal(0, pack1.ExitCode);

        var tarPath = Path.Combine(_tempRoot, "data", "out.tar");
        var hash1 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(tarPath)));

        var diff = await RunToolAsync("lfs", "diff");
        Assert.Equal(0, diff.ExitCode);

        // Repack with --force must produce identical bytes.
        var pack2 = await RunToolAsync("lfs", "pack", "--force");
        Assert.Equal(0, pack2.ExitCode);
        var hash2 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(tarPath)));
        Assert.Equal(hash1, hash2);

        // Delete source and unpack cleanly.
        Directory.Delete(sourceDir, recursive: true);
        var unpack = await RunToolAsync("lfs", "unpack");
        Assert.Equal(0, unpack.ExitCode);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(sourceDir, "a.txt")));
        Assert.Equal("world-123", File.ReadAllText(Path.Combine(sourceDir, "sub", "b.bin")));

        // Extra file is removed only when --clean is passed.
        var extraPath = Path.Combine(sourceDir, "extra.tmp");
        File.WriteAllText(extraPath, "stale");
        var diffWithExtra = await RunToolAsync("lfs", "diff");
        Assert.Equal(1, diffWithExtra.ExitCode);

        var unpackClean = await RunToolAsync("lfs", "unpack", "--clean");
        Assert.Equal(0, unpackClean.ExitCode);
        Assert.False(File.Exists(extraPath));
    }

    [Fact]
    public async Task RefusesUnfetchedLfsPointerOnUnpackAndPack()
    {
        var tarPath = Path.Combine(_tempRoot, "data", "out.tar");
        Directory.CreateDirectory(Path.GetDirectoryName(tarPath)!);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "data", "out"));
        File.WriteAllText(tarPath,
            "version https://git-lfs.github.com/spec/v1\noid sha256:0000000000000000000000000000000000000000000000000000000000000000\nsize 10\n");

        WriteLfsConfig(
            """
            lfs:
              archives:
                - name: sample
                  archive: data/out.tar
                  source: data/out
            """);

        var diff = await RunToolAsync("lfs", "diff");
        Assert.Equal(1, diff.ExitCode);
        Assert.Contains("lfs-pointer", diff.StandardOutput);

        var unpack = await RunToolAsync("lfs", "unpack");
        Assert.NotEqual(0, unpack.ExitCode);

        var pack = await RunToolAsync("lfs", "pack");
        Assert.NotEqual(0, pack.ExitCode);
    }

    [Fact]
    public async Task RejectsManifestPathEscapingRepoRoot()
    {
        WriteLfsConfig(
            """
            lfs:
              archives:
                - name: escape
                  archive: ../outside.tar
                  source: data/out
            """);

        var result = await RunToolAsync("lfs", "diff");
        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public async Task RejectsTarEntryEscapingSourceDirectory()
    {
        var tarPath = Path.Combine(_tempRoot, "data", "evil.tar");
        Directory.CreateDirectory(Path.GetDirectoryName(tarPath)!);
        using (var fs = File.Create(tarPath))
        using (var writer = new TarWriter(fs, TarEntryFormat.Pax, leaveOpen: false))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "../escaped.txt")
            {
                DataStream = new MemoryStream("boom"u8.ToArray()),
            };
            writer.WriteEntry(entry);
        }

        WriteLfsConfig(
            """
            lfs:
              archives:
                - name: evil
                  archive: data/evil.tar
                  source: data/out
            """);

        var result = await RunToolAsync("lfs", "unpack");
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "data", "escaped.txt")));
    }

    private void WriteLfsConfig(string yaml)
    {
        var dir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "lfs.yaml"), yaml);
    }

    private Task<BufferedCommandResult> RunToolAsync(params string[] args)
    {
        return Cli.Wrap("dotnet")
            .WithWorkingDirectory(_tempRoot)
            .WithArguments([typeof(Program).Assembly.Location, .. args])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
    }
}
