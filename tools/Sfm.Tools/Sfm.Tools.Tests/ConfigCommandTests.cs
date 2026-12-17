using System.Text.Json.Nodes;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class ConfigCommandTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"sfm-config-test-{Guid.NewGuid():N}");

    public ConfigCommandTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LayeredMerge_PreservesOrderTypesArrayReplacementAndNoLocal()
    {
        WriteFile("tools/deno/demo/appsettings.yaml", """
            game:
              name: DefaultName
            version: "1.0.0"
            concurrency: 4
            enabled: false
            items:
              - a
              - b
              - c
            nested:
              fromDefaults: 1
              shared: defaults
            """);

        WriteFile("game.yaml", """
            game:
              name: RealGame
              version: "1.0.0"
            items:
              - x
            nested:
              fromGame: 2
              shared: game
            """);

        WriteFile("config/demo.yaml", """
            # comment-only file should be treated as empty mapping
            """);

        WriteFile("game.local.yaml", """
            concurrency: 12
            enabled: true
            nested:
              shared: game-local
            """);

        WriteFile("config/demo.local.yaml", """
            nested:
              shared: tool-local
            emptyList: []
            """);

        // Layer precedence: tool defaults < game.yaml < config/demo.yaml < game.local.yaml < config/demo.local.yaml
        var dumpJson = await RunToolAsync("config", "dump", "--tool", "demo", "--format", "json", "--repo-root", _tempRoot);
        Assert.Equal(0, dumpJson.ExitCode);

        var root = JsonNode.Parse(dumpJson.StandardOutput)!.AsObject();
        Assert.Equal("RealGame", root["game"]!["name"]!.GetValue<string>());
        Assert.Equal("1.0.0", root["game"]!["version"]!.GetValue<string>());
        Assert.Equal(12L, root["concurrency"]!.GetValue<long>());
        Assert.True(root["enabled"]!.GetValue<bool>());
        Assert.Equal("tool-local", root["nested"]!["shared"]!.GetValue<string>());
        Assert.Equal(1L, root["nested"]!["fromDefaults"]!.GetValue<long>());
        Assert.Equal(2L, root["nested"]!["fromGame"]!.GetValue<long>());

        // Arrays must be replaced wholesale (not merged by index).
        var items = root["items"]!.AsArray();
        Assert.Single(items);
        Assert.Equal("x", items[0]!.GetValue<string>());

        // --no-local skips game.local.yaml and config/demo.local.yaml
        var noLocal = await RunToolAsync("config", "get", "nested.shared", "--tool", "demo", "--no-local", "--repo-root", _tempRoot);
        Assert.Equal(0, noLocal.ExitCode);
        Assert.Equal("game", noLocal.StandardOutput.Trim());

        // --explain reports winning layer and skipped layers cleanly
        var explain = await RunToolAsync("config", "get", "nested.shared", "--tool", "demo", "--no-local", "--explain", "--format", "json", "--repo-root", _tempRoot);
        Assert.Equal(0, explain.ExitCode);
        var explainJson = JsonNode.Parse(explain.StandardOutput)!.AsObject();
        Assert.Equal("game.yaml", explainJson["source"]!.GetValue<string>());
        Assert.Equal("skipped-no-local", explainJson["layers"]![3]!["status"]!.GetValue<string>());

        // YAML dump preserves string quoting vs scalars
        var dumpYaml = await RunToolAsync("config", "dump", "--tool", "demo", "--format", "yaml", "--repo-root", _tempRoot);
        Assert.Equal(0, dumpYaml.ExitCode);
        Assert.Contains("RealGame", dumpYaml.StandardOutput);
    }

    [Fact]
    public async Task SelectorsRawFormattingAndRootDiscovery_FollowContract()
    {
        WriteFile("game.yaml", """
            game:
              exeName: DemoGame
            list:
              - alpha
              - beta
            empty: []
            explicitNull: null
            withNewline:
              - "line1\nline2"
            withNull:
              - ok
              - null
            packages:
              com.unity.ugui: "1.0.0"
            """);

        var nestedDir = Path.Combine(_tempRoot, "a", "b", "c");
        Directory.CreateDirectory(nestedDir);

        var rootRes = await RunToolAsync("config", "root", "--from", nestedDir);
        Assert.Equal(0, rootRes.ExitCode);
        Assert.Equal(_tempRoot, rootRes.StandardOutput.Trim());

        // Optional leading dot + quoted key with dots
        var pkgRes = await RunToolAsync("config", "get", ".packages[\"com.unity.ugui\"]", "--repo-root", _tempRoot);
        Assert.Equal(0, pkgRes.ExitCode);
        Assert.Equal("1.0.0", pkgRes.StandardOutput.Trim());

        // Index selector
        var idxRes = await RunToolAsync("config", "get", "list[1]", "--repo-root", _tempRoot);
        Assert.Equal(0, idxRes.ExitCode);
        Assert.Equal("beta", idxRes.StandardOutput.Trim());

        // Scalar array in raw prints one element per line
        var arrRes = await RunToolAsync("config", "get", "list", "--repo-root", _tempRoot);
        Assert.Equal(0, arrRes.ExitCode);
        Assert.Equal(["alpha", "beta"], arrRes.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        // Empty array in raw prints nothing with exit code 0
        var emptyRes = await RunToolAsync("config", "get", "empty", "--repo-root", _tempRoot);
        Assert.Equal(0, emptyRes.ExitCode);
        Assert.Equal(string.Empty, emptyRes.StandardOutput);

        // Missing key and explicit null return exit 1, unless --default is passed
        var missingRes = await RunToolAsync("config", "get", "does.not.exist", "--repo-root", _tempRoot);
        Assert.Equal(1, missingRes.ExitCode);

        var nullRes = await RunToolAsync("config", "get", "explicitNull", "--repo-root", _tempRoot);
        Assert.Equal(1, nullRes.ExitCode);

        var fallbackRes = await RunToolAsync("config", "get", "explicitNull", "--default", "fallback-val", "--repo-root", _tempRoot);
        Assert.Equal(0, fallbackRes.ExitCode);
        Assert.Equal("fallback-val", fallbackRes.StandardOutput.Trim());

        // Non-scalar object, array with null, and array with newline are rejected in raw mode (exit 1)
        Assert.Equal(1, (await RunToolAsync("config", "get", "game", "--repo-root", _tempRoot)).ExitCode);
        Assert.Equal(1, (await RunToolAsync("config", "get", "withNull", "--repo-root", _tempRoot)).ExitCode);
        Assert.Equal(1, (await RunToolAsync("config", "get", "withNewline", "--repo-root", _tempRoot)).ExitCode);
    }

    [Fact]
    public async Task RejectsEscapingToolSlugSymlinksDuplicateKeysAndInvalidUsage()
    {
        WriteFile("game.yaml", "game:\n  name: Test\n");

        // Escaping --tool slugs must fail with exit 2
        Assert.Equal(2, (await RunToolAsync("config", "dump", "--tool", "../escape", "--repo-root", _tempRoot)).ExitCode);
        Assert.Equal(2, (await RunToolAsync("config", "dump", "--tool", "a/b", "--repo-root", _tempRoot)).ExitCode);

        // Invalid selector syntax fails with exit 2
        Assert.Equal(2, (await RunToolAsync("config", "get", "a..b", "--repo-root", _tempRoot)).ExitCode);
        Assert.Equal(2, (await RunToolAsync("config", "get", "a[-1]", "--repo-root", _tempRoot)).ExitCode);

        // dump --format raw fails with exit 2
        Assert.Equal(2, (await RunToolAsync("config", "dump", "--format", "raw", "--repo-root", _tempRoot)).ExitCode);

        // Symlinked config file is rejected with exit 2
        var outsideFile = Path.Combine(Path.GetTempPath(), $"sfm-outside-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(outsideFile, "secret: leaked\n");
            var localLink = Path.Combine(_tempRoot, "game.local.yaml");
            File.CreateSymbolicLink(localLink, outsideFile);

            var symlinkRes = await RunToolAsync("config", "dump", "--repo-root", _tempRoot);
            Assert.Equal(2, symlinkRes.ExitCode);
            File.Delete(localLink);
        }
        finally
        {
            if (File.Exists(outsideFile))
            {
                File.Delete(outsideFile);
            }
        }

        // Duplicate YAML keys fail with exit 2
        WriteFile("game.local.yaml", "dup: 1\ndup: 2\n");
        var dupRes = await RunToolAsync("config", "dump", "--repo-root", _tempRoot);
        Assert.Equal(2, dupRes.ExitCode);
    }

    [Fact]
    public async Task DefaultsInDoubleDotPrefixedDirectoryStayRepoRelative()
    {
        WriteFile("game.yaml", "game:\n  name: Test\n");
        WriteFile("..notes/defaults.yaml", "custom:\n  value: 42\n");

        var defaultsPath = Path.Combine(_tempRoot, "..notes", "defaults.yaml");
        var res = await RunToolAsync(
            "config", "get", "custom.value",
            "--defaults", defaultsPath,
            "--explain",
            "--format", "json",
            "--repo-root", _tempRoot);
        Assert.Equal(0, res.ExitCode);

        var doc = JsonNode.Parse(res.StandardOutput)!.AsObject();
        Assert.Equal("..notes/defaults.yaml", doc["source"]!.GetValue<string>());
    }

    private void WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_tempRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    private static async Task<BufferedCommandResult> RunToolAsync(params string[] args)
    {
        var dllPath = typeof(Program).Assembly.Location;
        return await Cli.Wrap("dotnet")
            .WithArguments([dllPath, .. args])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync();
    }
}
