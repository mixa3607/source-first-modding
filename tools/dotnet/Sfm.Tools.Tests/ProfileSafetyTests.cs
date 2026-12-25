using System.Reflection;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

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
        File.WriteAllText(Path.Combine(_repo, "game.yaml"), "game:\n  exeName: TestGame\n  scriptingBackend: il2cpp\n");
        File.WriteAllText(Path.Combine(Source, "asset"), "original");
        File.WriteAllText(Path.Combine(Source, "Data/settings"), "defaults");
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                  """);
    }

    public void Dispose() => Directory.Delete(_repo, true);
    private void Configure(string yaml) => File.WriteAllText(Path.Combine(Profile, "profile.yaml"), yaml);
    private Task<int> Prepare() => Program.Main(["profile", "sync", Profile]);

    [Fact]
    public async Task UnchangedCopiesAreNotRecreated()
    {
        Assert.Equal(0, await Prepare());
        var paths = new[] { Path.Combine(Output, "Data/settings"), Path.Combine(Output, "asset") };
        var before = await Metadata(paths);
        Assert.Equal(0, await Prepare());
        Assert.Equal(before, await Metadata(paths));
    }

    [Fact]
    public async Task ChangedAndMissingCopiesAreRestored()
    {
        Assert.Equal(0, await Prepare());
        File.WriteAllText(Path.Combine(Source, "Data/settings"), "new defaults");
        File.Delete(Path.Combine(Output, "asset"));
        Assert.Equal(0, await Prepare());
        Assert.Equal("new defaults", File.ReadAllText(Path.Combine(Output, "Data/settings")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Output, "asset")));
    }

    [Fact]
    public async Task LaterLayerCopyReplacesEarlierCopyAndKeepsExtraFiles()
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

        var extra = Path.Combine(Output, "runtime.log");
        File.WriteAllText(extra, "keep");

        var replacement = Directory.CreateDirectory(Path.Combine(_repo, "replacement"));
        var replacementAsset = Path.Combine(replacement.FullName, "asset");
        File.WriteAllText(replacementAsset, "replacement");

        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                    - name: replacement
                      root: /replacement
                      operations:
                        - {mode: copy, path: /asset}
                  """);
        Assert.Equal(0, await Prepare());
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(Output, "asset")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Source, "asset")));
        Assert.Equal("keep", File.ReadAllText(extra));
    }

    private async Task<string> Metadata(string[] paths)
    {
        // ctime changes on copy/relink even if size, mtime and inode happen to match.
        var result = await Cli.Wrap("stat")
            .WithArguments(["--printf", "%d:%i %h %s %y %z\n", "--", .. paths])
            .ExecuteBufferedAsync();
        return result.StandardOutput;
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
    public async Task BepInExConfigSetCreatesPatchesPreservesCommentsAndIsIdempotent()
    {
        var configPath = Path.Combine(Output, "BepInEx/config/mixa3607.sfm.runtimemcp.cfg");
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                    - name: cfg-base
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/mixa3607.sfm.runtimemcp.cfg
                          bepinexConfigSet:
                            MCP:
                              Enabled: "false"
                              Port: "17891"
                    - name: cfg-override
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/mixa3607.sfm.runtimemcp.cfg
                          bepinexConfigSet:
                            MCP:
                              Enabled: "true"
                              ForceRunInBackground: "true"
                  """);

        Assert.Equal(0, await Prepare());
        var created = File.ReadAllText(configPath);
        Assert.Contains("[MCP]", created);
        Assert.Contains("Enabled = true", created);
        Assert.Contains("Port = 17891", created);
        Assert.Contains("ForceRunInBackground = true", created);

        var before = await Metadata([configPath]);
        Assert.Equal(0, await Prepare());
        Assert.Equal(before, await Metadata([configPath]));

        // Simulate plugin adding descriptions, extra keys, and changing a managed setting.
        File.WriteAllText(configPath, """
                                      ## Settings file created by plugin
                                      [MCP]

                                      ## Enable MCP server on startup
                                      # Setting type: Boolean
                                      Enabled = false

                                      # Kept setting
                                      MaxRequestsPerFrame = 8

                                      # Banner for OtherSection
                                      [OtherSection]
                                      Keep = yes
                                      """);
        Assert.Equal(0, await Prepare());
        var patched = File.ReadAllText(configPath);
        Assert.Contains("## Enable MCP server on startup", patched);
        Assert.Contains("Enabled = true", patched);
        Assert.Contains("MaxRequestsPerFrame = 8", patched);
        Assert.Contains("Port = 17891", patched);
        Assert.Contains("ForceRunInBackground = true", patched);
        Assert.Contains("# Banner for OtherSection", patched);
        Assert.True(patched.IndexOf("Port = 17891", StringComparison.Ordinal) < patched.IndexOf("# Banner for OtherSection", StringComparison.Ordinal));
        Assert.Contains("[OtherSection]", patched);
        Assert.Contains("Keep = yes", patched);
    }

    [Fact]
    public async Task BepInExConfigSetRejectsCfgOverlapAndOutsidePaths()
    {
        // Copy operation targeting /BepInEx/config/*.cfg fails (even with different casing).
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
    public async Task LocalProfilesDirMapsRepoRelativePathReportsRunDirAndRejectsOverlap()
    {
        var localRoot = Directory.CreateTempSubdirectory("sfm-profiles-local-").FullName;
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
        }
        finally
        {
            Directory.Delete(localRoot, true);
        }
    }

    [Fact]
    public async Task UnityProjectRootPlaceholderResolvesFromLocalDirAndRejectsTraversal()
    {
        var unityDir = Directory.CreateTempSubdirectory("sfm-unity-local-").FullName;
        try
        {
            var buildDir = Path.Combine(unityDir, "Builds/StandaloneWindows64");
            Directory.CreateDirectory(buildDir);
            File.WriteAllText(Path.Combine(buildDir, "TestGame.exe"), "rebuilt-exe");

            File.WriteAllText(Path.Combine(_repo, "game.local.yaml"), $"unityProject:\n  localDir: {unityDir}\n");
            Configure("""
                      layers:
                        - name: rebuilt
                          root: $unityProject/Builds/StandaloneWindows64
                          operations:
                            - {mode: copy, path: /}
                      """);

            Assert.Equal(0, await Prepare());
            Assert.Equal("rebuilt-exe", File.ReadAllText(Path.Combine(Output, "TestGame.exe")));

            // Escaping unityProject.localDir via '..' must be refused.
            Configure("""
                      layers:
                        - name: escaped
                          root: $unityProject/../outside
                          operations:
                            - {mode: copy, path: /}
                      """);
            Assert.NotEqual(0, await Prepare());
        }
        finally
        {
            Directory.Delete(unityDir, true);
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

    [Fact]
    public async Task CompileEvalPromotesTailExpressionsExecutesVoidStatementsAndReportsErrors()
    {
        Directory.CreateDirectory(Path.Combine(_repo, "extracted/bepinex-libs/output/core"));
        Directory.CreateDirectory(Path.Combine(_repo, "extracted/bepinex-libs/output/interop"));

        var exprScript = Path.Combine(_repo, "expr.cs");
        File.WriteAllText(exprScript, """
                                      var items = new[] { 2, 4, 6 };
                                      items.Sum() + Helper.Offset
                                      static class Helper { public const int Offset = 30; }
                                      """);
        var exprOut = Path.Combine(_repo, "expr.json");
        Assert.Equal(0, await Program.Main(["profile", "compile-eval", "--file", exprScript, "--repo-root", _repo, "-o", exprOut]));

        using (var doc = JsonDocument.Parse(File.ReadAllText(exprOut)))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var pe = Convert.FromBase64String(doc.RootElement.GetProperty("assemblyBase64").GetString()!);
            var entryType = doc.RootElement.GetProperty("entryType").GetString()!;
            var entryMethod = doc.RootElement.GetProperty("entryMethod").GetString()!;
            var asm = Assembly.Load(pe);
            var value = asm.GetType(entryType)!.GetMethod(entryMethod)!.Invoke(null, null);
            Assert.Equal(42, value);
        }

        var voidScript = Path.Combine(_repo, "void.cs");
        File.WriteAllText(voidScript, """
                                      var list = new List<int>();
                                      list.Add(1);
                                      if (list.Count == 1) return;
                                      """);
        var voidOut = Path.Combine(_repo, "void.json");
        Assert.Equal(0, await Program.Main(["profile", "compile-eval", "--file", voidScript, "--repo-root", _repo, "-o", voidOut]));
        using (var doc = JsonDocument.Parse(File.ReadAllText(voidOut)))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var pe = Convert.FromBase64String(doc.RootElement.GetProperty("assemblyBase64").GetString()!);
            var asm = Assembly.Load(pe);
            var value = asm.GetType(doc.RootElement.GetProperty("entryType").GetString()!)!
                .GetMethod(doc.RootElement.GetProperty("entryMethod").GetString()!)!
                .Invoke(null, null);
            Assert.Null(value);
        }

        var badScript = Path.Combine(_repo, "bad.cs");
        File.WriteAllText(badScript, "var ok = 1;\nDoesNotExistSymbol + 1");
        var badOut = Path.Combine(_repo, "bad.json");
        Assert.Equal(0, await Program.Main(["profile", "compile-eval", "--file", badScript, "--repo-root", _repo, "-o", badOut]));
        using (var doc = JsonDocument.Parse(File.ReadAllText(badOut)))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            var diag = doc.RootElement.GetProperty("diagnostics")[0].GetString()!;
            Assert.Contains("(2,", diag);
            Assert.Contains("CS0103", diag);
        }
    }

    private static string? ReadYamlScalar(string path, string key)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty(key, out var prop) && prop.ValueKind != JsonValueKind.Null
            ? prop.GetString()
            : null;
    }

    private static async Task TouchExact(string path, string timestamp) =>
        await Cli.Wrap("touch")
            .WithArguments(["-d", timestamp, "--", path])
            .ExecuteAsync(TestContext.Current.CancellationToken);
}
