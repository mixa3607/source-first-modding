using CliWrap;
using CliWrap.Buffered;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Tests;

public sealed class ProfileSafetyTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("sfm-profile-").FullName;

    private string Source => Path.Combine(_repo, "original/files");
    private string Profile => Path.Combine(_repo, "profiles/test");
    private string Output => Path.Combine(Profile, ".run");

    public ProfileSafetyTests()
    {
        Directory.CreateDirectory(Path.Combine(Source, "Data"));
        Directory.CreateDirectory(Profile);
        File.WriteAllText(Path.Combine(_repo, "game.yaml"), "game:\n  exeName: TestGame\n");
        File.WriteAllText(Path.Combine(Source, "asset"), "original");
        File.WriteAllText(Path.Combine(Source, "Data/settings"), "defaults");
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                        - {mode: hardlink, path: /asset}
                  """);
    }

    public void Dispose() => Directory.Delete(_repo, true);
    private void Configure(string yaml) => File.WriteAllText(Path.Combine(Profile, "profile.yaml"), yaml);
    private Task<int> Prepare() => Program.Main(["profile", "sync", Profile]);

    [Fact]
    public async Task UnchangedCopiesAndHardlinksAreNotRecreated()
    {
        Assert.Equal(0, await Prepare());
        var paths = new[] { Path.Combine(Output, "Data/settings"), Path.Combine(Output, "asset") };
        var before = await Metadata(paths);
        Assert.Equal(0, await Prepare());
        Assert.Equal(before, await Metadata(paths));
    }

    [Fact]
    public async Task ChangedCopiesAndMissingHardlinksAreRestored()
    {
        Assert.Equal(0, await Prepare());
        File.WriteAllText(Path.Combine(Source, "Data/settings"), "new defaults");
        File.Delete(Path.Combine(Output, "asset"));
        Assert.Equal(0, await Prepare());
        Assert.Equal("new defaults", File.ReadAllText(Path.Combine(Output, "Data/settings")));
        File.WriteAllText(Path.Combine(Source, "asset"), "updated");
        Assert.Equal("updated", File.ReadAllText(Path.Combine(Output, "asset")));
    }

    [Fact]
    public async Task HardlinkSwitchesSourceEvenWhenSizeAndTimeMatch()
    {
        Assert.Equal(0, await Prepare());
        var replacement = Directory.CreateDirectory(Path.Combine(_repo, "replacement"));
        var source = Path.Combine(replacement.FullName, "asset");
        File.Copy(Path.Combine(Source, "asset"), source);
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                        - {mode: hardlink, path: /asset}
                    - name: replacement
                      root: /replacement
                      operations:
                        - {mode: hardlink, path: /asset}
                  """);
        Assert.Equal(0, await Prepare());
        File.WriteAllText(source, "replacement");
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(Output, "asset")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Source, "asset")));
    }

    private async Task<string> Metadata(string[] paths)
    {
        // ctime changes on copy/relink even if size, mtime and inode happen to match.
        var result = await Cli.Wrap("stat")
            .WithArguments(["--printf", "%d:%i %h %s %y %z\n", "--", .. paths])
            .ExecuteBufferedAsync();
        return result.StandardOutput;
    }

    [Fact]
    public async Task CopyOverrideDetachesHardlinkAndKeepsExtraFiles()
    {
        var cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            Assert.Equal(0, await Prepare());
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
        }

        var source = Path.Combine(Source, "asset");
        var target = Path.Combine(Output, "asset");
        File.WriteAllText(source, "updated");
        Assert.Equal("updated", File.ReadAllText(target));
        var extra = Path.Combine(Output, "runtime.log");
        File.WriteAllText(extra, "keep");
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                  """);
        Assert.Equal(0, await Prepare());
        File.WriteAllText(target, "modified");
        Assert.Equal("updated", File.ReadAllText(source));
        Assert.Equal("keep", File.ReadAllText(extra));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Data")]
    public async Task LinkedOutputDirectoryCannotRedirectWrites(string relativePath)
    {
        Assert.Equal(0, await Prepare());
        var target = Path.Combine(Output, relativePath);
        Directory.Delete(target, true);
        Directory.CreateSymbolicLink(target, Path.Combine(Source, relativePath));
        Assert.NotEqual(0, await Prepare());
        Assert.Equal("original", File.ReadAllText(Path.Combine(Source, "asset")));
        Assert.Equal("defaults", File.ReadAllText(Path.Combine(Source, "Data/settings")));
    }

    [Fact]
    public async Task ExternalLayerFromFileSupportsNameOverrideAndDisabledSwitch()
    {
        var modA = Path.Combine(_repo, "mods/modA");
        var modB = Path.Combine(_repo, "mods/modB");
        Directory.CreateDirectory(Path.Combine(modA, "payload"));
        Directory.CreateDirectory(Path.Combine(modB, "payload"));
        File.WriteAllText(Path.Combine(modA, "payload/modA.dll"), "a");
        File.WriteAllText(Path.Combine(modB, "payload/modB.dll"), "b");
        File.WriteAllText(Path.Combine(modA, "layer.yaml"), """
                                                           name: mod-a
                                                           root: /mods/modA/payload
                                                           operations:
                                                             - {mode: copy, path: /}
                                                           """);
        File.WriteAllText(Path.Combine(modB, "layer.yaml"), """
                                                           name: mod-b
                                                           root: /mods/modB/payload
                                                           operations:
                                                             - {mode: copy, path: /}
                                                           """);

        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                    - from: /mods/modA/layer.yaml
                      name: mod-a-custom
                    - from: /mods/modB/layer.yaml
                      disabled: true
                  """);

        Assert.Equal(0, await Prepare());
        Assert.Equal("a", File.ReadAllText(Path.Combine(Output, "modA.dll")));
        Assert.False(File.Exists(Path.Combine(Output, "modB.dll")));

        Configure("""
                  layers:
                    - from: /mods/modA/layer.yaml
                      root: /mods/modA/payload
                  """);
        Assert.NotEqual(0, await Prepare());
    }

    [Fact]
    public async Task ExternalLayerFromCannotEscapeRepoOrUseSymlink()
    {
        var modDir = Path.Combine(_repo, "mods/modA");
        Directory.CreateDirectory(modDir);
        var realLayer = Path.Combine(modDir, "layer.yaml");
        File.WriteAllText(realLayer, """
                                     name: mod-a
                                     root: /original/files
                                     operations:
                                       - {mode: copy, path: /}
                                     """);
        var linkedLayer = Path.Combine(modDir, "linked.yaml");
        File.CreateSymbolicLink(linkedLayer, realLayer);

        Configure("""
                  layers:
                    - from: /../outside.yaml
                  """);
        Assert.NotEqual(0, await Prepare());

        Configure("""
                  layers:
                    - from: /mods/modA/linked.yaml
                  """);
        Assert.NotEqual(0, await Prepare());
    }

    [Fact]
    public async Task BepInExConfigSetCreatesPatchesPreservesCommentsAndIsIdempotent()
    {
        var configPath = Path.Combine(Output, "BepInEx/config/com.sinai.unityexplorer.cfg");
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                    - name: cfg-base
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/com.sinai.unityexplorer.cfg
                          bepinexConfigSet:
                            UnityExplorer:
                              Hide On Startup: "false"
                              MCP Enabled: "true"
                    - name: cfg-override
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/com.sinai.unityexplorer.cfg
                          bepinexConfigSet:
                            UnityExplorer:
                              Hide On Startup: "true"
                              MCP Allow Dangerous Operations: "true"
                  """);

        Assert.Equal(0, await Prepare());
        var created = File.ReadAllText(configPath);
        Assert.Contains("[UnityExplorer]", created);
        Assert.Contains("Hide On Startup = true", created);
        Assert.Contains("MCP Enabled = true", created);
        Assert.Contains("MCP Allow Dangerous Operations = true", created);

        var before = await Metadata([configPath]);
        Assert.Equal(0, await Prepare());
        Assert.Equal(before, await Metadata([configPath]));

        // Simulate plugin adding descriptions, extra keys, and changing a managed setting.
        File.WriteAllText(configPath, """
                                      ## Settings file created by plugin
                                      [UnityExplorer]

                                      ## Hide UI on startup
                                      # Setting type: Boolean
                                      Hide On Startup = false

                                      # Kept setting
                                      MCP Auth Token = secret-token

                                      [OtherSection]
                                      Keep = yes
                                      """);
        Assert.Equal(0, await Prepare());
        var patched = File.ReadAllText(configPath);
        Assert.Contains("## Hide UI on startup", patched);
        Assert.Contains("Hide On Startup = true", patched);
        Assert.Contains("MCP Auth Token = secret-token", patched);
        Assert.Contains("MCP Enabled = true", patched);
        Assert.Contains("MCP Allow Dangerous Operations = true", patched);
        Assert.Contains("[OtherSection]", patched);
        Assert.Contains("Keep = yes", patched);
    }

    [Fact]
    public async Task BepInExConfigSetRejectsPathOverlapUnquotedBooleansHardlinksAndSymlinks()
    {
        // Copy operation targeting /BepInEx/config/ fails (even with different casing).
        var cfgSourceDir = Directory.CreateDirectory(Path.Combine(_repo, "bad-cfg/bepinex/config"));
        File.WriteAllText(Path.Combine(cfgSourceDir.FullName, "foo.cfg"), "[S]\nK = V\n");
        Configure("""
                  layers:
                    - name: bad
                      root: /bad-cfg
                      operations:
                        - {mode: copy, path: /}
                  """);
        Assert.NotEqual(0, await Prepare());

        // bepinexConfigSet targeting outside /BepInEx/config/*.cfg fails.
        Configure("""
                  layers:
                    - name: bad
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/other.cfg
                          bepinexConfigSet:
                            Section:
                              Key: "true"
                  """);
        Assert.NotEqual(0, await Prepare());

        // Unquoted boolean fails deserialization.
        Configure("""
                  layers:
                    - name: bad
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/test.cfg
                          bepinexConfigSet:
                            Section:
                              Key: true
                  """);
        Assert.NotEqual(0, await Prepare());

        // Valid config profile.
        Configure("""
                  layers:
                    - name: cfg
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/test.cfg
                          bepinexConfigSet:
                            Section:
                              Key: "true"
                  """);

        // Hardlinked file in .run conflicts with bepinexConfigSet.
        var target = Path.Combine(Output, "BepInEx/config/test.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var outside = Path.Combine(_repo, "outside.cfg");
        File.WriteAllText(outside, "[Section]\nKey = false\n");
        await Cli.Wrap("ln").WithArguments(["--", outside, target]).ExecuteAsync(TestContext.Current.CancellationToken);
        Assert.NotEqual(0, await Prepare());
        Assert.Equal("[Section]\nKey = false\n", File.ReadAllText(outside));

        // Symlinked config file in .run is refused.
        File.Delete(target);
        File.CreateSymbolicLink(target, outside);
        Assert.NotEqual(0, await Prepare());
        Assert.Equal("[Section]\nKey = false\n", File.ReadAllText(outside));
    }

    [Fact]
    public async Task DirectoryVsFileConflictsRespectEmptyAndNonEmptyDirectories()
    {
        // Replacing an empty directory (even with nested empty dirs) succeeds.
        Directory.CreateDirectory(Path.Combine(Output, "asset/empty-nested"));
        Assert.Equal(0, await Prepare());
        Assert.True(File.Exists(Path.Combine(Output, "asset")));

        // Replacing a non-empty directory containing an extra file fails.
        File.Delete(Path.Combine(Output, "asset"));
        Directory.CreateDirectory(Path.Combine(Output, "asset"));
        File.WriteAllText(Path.Combine(Output, "asset/extra.txt"), "keep");
        Assert.NotEqual(0, await Prepare());
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Output, "asset/extra.txt")));

        // Existing extra file blocking a required parent directory fails.
        Directory.Delete(Path.Combine(Output, "asset"), true);
        Directory.Delete(Path.Combine(Output, "Data"), true);
        File.WriteAllText(Path.Combine(Output, "Data"), "blocking-file");
        Assert.NotEqual(0, await Prepare());
        Assert.Equal("blocking-file", File.ReadAllText(Path.Combine(Output, "Data")));
    }

    [Fact]
    public async Task LocalProfilesDirMapsRepoRelativePathReportsRunDirAndRejectsOverlapOrSymlinks()
    {
        var localRoot = Directory.CreateTempSubdirectory("sfm-profiles-local-").FullName;
        var symlinkParent = Directory.CreateTempSubdirectory("sfm-profiles-link-").FullName;
        try
        {
            Configure("""
                      layers:
                        - name: original
                          root: /original/files
                          operations:
                            - {mode: copy, path: /}
                      """);
            File.WriteAllText(Path.Combine(_repo, "game.local.yaml"), $"profiles:\n  localDir: {localRoot}\n");

            var expectedRunDir = Path.Combine(localRoot, "profiles/test");
            var resultPath = Path.Combine(_repo, "sync-result.yaml");
            Assert.Equal(0, await Program.Main(["profile", "sync", Profile, "-o", resultPath]));

            Assert.Equal(expectedRunDir, ReadYamlScalar(resultPath, "runDir"));
            Assert.Equal("original", File.ReadAllText(Path.Combine(expectedRunDir, "asset")));
            Assert.False(Directory.Exists(Output));

            // Overlapping repo directory is refused.
            File.WriteAllText(Path.Combine(_repo, "game.local.yaml"), $"profiles:\n  localDir: {Path.Combine(_repo, "runs")}\n");
            Assert.NotEqual(0, await Prepare());

            // Containing repo directory is refused.
            File.WriteAllText(Path.Combine(_repo, "game.local.yaml"), $"profiles:\n  localDir: {Path.GetDirectoryName(_repo)}\n");
            Assert.NotEqual(0, await Prepare());

            // Symlinked localDir is refused.
            var linkedLocalDir = Path.Combine(symlinkParent, "linked");
            Directory.CreateSymbolicLink(linkedLocalDir, localRoot);
            File.WriteAllText(Path.Combine(_repo, "game.local.yaml"), $"profiles:\n  localDir: {linkedLocalDir}\n");
            Assert.NotEqual(0, await Prepare());
        }
        finally
        {
            Directory.Delete(localRoot, true);
            Directory.Delete(symlinkParent, true);
        }
    }

    [Fact]
    public async Task CopySyncToleratesSingleNtfsTickMtimeDriftAndDetectsLargerChanges()
    {
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                  """);
        Assert.Equal(0, await Prepare());

        var sourceFile = Path.Combine(Source, "asset");
        var targetFile = Path.Combine(Output, "asset");

        // Align source to a non-100ns boundary and simulate NTFS 100ns tick rounding (+42ns) on target.
        await TouchExact(sourceFile, "2026-12-10 00:29:59.007773258 +0500");
        await TouchExact(targetFile, "2026-12-10 00:29:59.007773300 +0500");

        var before = await Metadata([targetFile]);
        Assert.Equal(0, await Prepare());
        Assert.Equal(before, await Metadata([targetFile]));

        // A same-size change exceeding 100ns (1ms) is detected and recopied.
        File.WriteAllText(sourceFile, "changed!");
        await TouchExact(sourceFile, "2026-12-10 00:29:59.008773258 +0500");
        Assert.Equal(0, await Prepare());
        Assert.Equal("changed!", File.ReadAllText(targetFile));
    }

    private static string? ReadYamlScalar(string path, string key)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(path)));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        return ((YamlScalarNode)root[new YamlScalarNode(key)]).Value;
    }

    private static async Task TouchExact(string path, string timestamp) =>
        await Cli.Wrap("touch")
            .WithArguments(["-d", timestamp, "--", path])
            .ExecuteAsync(TestContext.Current.CancellationToken);
}
