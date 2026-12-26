using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        var configPath = Path.Combine(Output, "BepInEx/config/Sfm.Mods.RuntimeControl.cfg");
        Configure("""
                  layers:
                    - name: original
                      root: /original/files
                      operations:
                        - {mode: copy, path: /}
                    - name: cfg-base
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/Sfm.Mods.RuntimeControl.cfg
                          bepinexConfigSet:
                            RuntimeControl:
                              Enabled: "false"
                              Port: "0"
                    - name: cfg-override
                      operations:
                        - mode: bepinexConfigSet
                          path: /BepInEx/config/Sfm.Mods.RuntimeControl.cfg
                          bepinexConfigSet:
                            RuntimeControl:
                              Enabled: "true"
                              ForceRunInBackground: "true"
                  """);

        Assert.Equal(0, await Prepare());
        var created = File.ReadAllText(configPath);
        Assert.Contains("[RuntimeControl]", created);
        Assert.Contains("Enabled = true", created);
        Assert.Contains("Port = 0", created);
        Assert.Contains("ForceRunInBackground = true", created);

        var before = await Metadata([configPath]);
        Assert.Equal(0, await Prepare());
        Assert.Equal(before, await Metadata([configPath]));

        // Simulate plugin adding descriptions, extra keys, and changing a managed setting.
        File.WriteAllText(configPath, """
                                      ## Settings file created by plugin
                                      [RuntimeControl]

                                      ## Enable RuntimeControl server on startup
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
        Assert.Contains("## Enable RuntimeControl server on startup", patched);
        Assert.Contains("Enabled = true", patched);
        Assert.Contains("MaxRequestsPerFrame = 8", patched);
        Assert.Contains("Port = 0", patched);
        Assert.Contains("ForceRunInBackground = true", patched);
        Assert.Contains("# Banner for OtherSection", patched);
        Assert.True(patched.IndexOf("Port = 0", StringComparison.Ordinal) < patched.IndexOf("# Banner for OtherSection", StringComparison.Ordinal));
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
    public async Task ProfileRuntimeCommandsCompileExecuteLogsAndScreenshotOverDiscoveryEndpoint()
    {
        Directory.CreateDirectory(Path.Combine(_repo, "extracted/bepinex-libs/output/core"));
        Directory.CreateDirectory(Path.Combine(_repo, "extracted/bepinex-libs/output/interop"));
        Assert.Equal(0, await Prepare());

        const string expectedToken = "0123456789abcdef0123456789abcdef";
        var samplePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01 };
        using var server = new LoopbackRuntimeStub(expectedToken, samplePng);
        var cacheDir = Path.Combine(Output, "BepInEx", "cache");
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(
            Path.Combine(cacheDir, "sfm-runtime-control.json"),
            $$"""{"pid":1234,"port":{{server.Port}},"token":"{{expectedToken}}","protocolVersion":1}""");

        // 1. Tail-expression C# compiles and runs through the stub's /eval endpoint.
        var exprScript = Path.Combine(_repo, "expr.cs");
        File.WriteAllText(exprScript, """
                                      var items = new[] { 2, 4, 6 };
                                      items.Sum() + Helper.Offset
                                      static class Helper { public const int Offset = 30; }
                                      """);
        var exprOut = Path.Combine(_repo, "expr.json");
        Assert.Equal(0, await Program.Main(["profile", "exec-cs", Profile, "-i", exprScript, "-o", exprOut]));
        using (var doc = JsonDocument.Parse(File.ReadAllText(exprOut)))
            Assert.Equal(42, doc.RootElement.GetProperty("returnValue").GetInt32());

        // 2. Void statement C# compiles and executes cleanly.
        var voidScript = Path.Combine(_repo, "void.cs");
        File.WriteAllText(voidScript, """
                                      var list = new List<int>();
                                      list.Add(1);
                                      if (list.Count == 1) return;
                                      """);
        var voidOut = Path.Combine(_repo, "void.json");
        Assert.Equal(0, await Program.Main(["profile", "exec-cs", Profile, "-i", voidScript, "-o", voidOut]));
        using (var doc = JsonDocument.Parse(File.ReadAllText(voidOut)))
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("returnValue").ValueKind);

        // 3. Compile errors return exit code 1 with mapped line diagnostics and do not hit /eval.
        var badScript = Path.Combine(_repo, "bad.cs");
        File.WriteAllText(badScript, "var ok = 1;\nDoesNotExistSymbol + 1");
        var badOut = Path.Combine(_repo, "bad.json");
        Assert.Equal(1, await Program.Main(["profile", "exec-cs", Profile, "-i", badScript, "-o", badOut]));
        using (var doc = JsonDocument.Parse(File.ReadAllText(badOut)))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            var diag = doc.RootElement.GetProperty("diagnostics")[0].GetString()!;
            Assert.Contains("(2,", diag);
            Assert.Contains("CS0103", diag);
        }

        // 4. Logs (--raw) and screenshot (-o) authenticate and return expected payloads.
        var logsOut = Path.Combine(_repo, "logs.txt");
        Assert.Equal(0, await Program.Main(["profile", "logs", Profile, "--limit", "10", "--level", "warning", "--since-id", "5", "--raw", "-o", logsOut]));
        Assert.Contains("[7] [2026-01-01T00:00:00Z] [Warning] [Test] sample warning", File.ReadAllText(logsOut));

        var shotOut = Path.Combine(_repo, "shots", "frame.png");
        Assert.Equal(0, await Program.Main(["profile", "screenshot", Profile, "--super-size", "2", "-o", shotOut]));
        Assert.Equal(samplePng, File.ReadAllBytes(shotOut));
        Assert.Equal(2, await Program.Main(["profile", "screenshot", Profile, "-o", "-"]));
    }

    private sealed class LoopbackRuntimeStub : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _expectedToken;
        private readonly byte[] _pngBytes;
        private readonly Task _loop;

        public int Port { get; }

        public LoopbackRuntimeStub(string expectedToken, byte[] pngBytes)
        {
            _expectedToken = expectedToken;
            _pngBytes = pngBytes;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    break;
                }

                await HandleContextAsync(ctx);
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx)
        {
            var res = ctx.Response;
            try
            {
                if (!string.Equals(ctx.Request.Headers["X-Sfm-Token"], _expectedToken, StringComparison.Ordinal))
                {
                    await WriteBytesAsync(res, 401, "application/json", """{"error":"unauthorized"}"""u8.ToArray());
                    return;
                }

                var path = ctx.Request.Url?.AbsolutePath;
                if (path == "/eval")
                {
                    using var doc = await JsonDocument.ParseAsync(ctx.Request.InputStream);
                    var pe = Convert.FromBase64String(doc.RootElement.GetProperty("assemblyBase64").GetString()!);
                    var asm = Assembly.Load(pe);
                    var value = asm.GetType(doc.RootElement.GetProperty("entryType").GetString()!)!
                        .GetMethod(doc.RootElement.GetProperty("entryMethod").GetString()!)!
                        .Invoke(null, null);
                    var payload = new JsonObject { ["returnValue"] = JsonValue.Create(value), ["logs"] = new JsonArray() };
                    await WriteBytesAsync(res, 200, "application/json", Encoding.UTF8.GetBytes(payload.ToJsonString()));
                }
                else if (path == "/logs")
                {
                    var payload = """{"entries":[{"id":7,"timestampUtc":"2026-01-01T00:00:00Z","level":"Warning","source":"Test","message":"sample warning"}],"returnedCount":1,"matchedCount":1,"truncated":false,"nextId":8,"totalErrors":0,"totalWarnings":1}""";
                    await WriteBytesAsync(res, 200, "application/json", Encoding.UTF8.GetBytes(payload));
                }
                else if (path == "/screenshot")
                {
                    res.Headers["X-Image-Width"] = "640";
                    res.Headers["X-Image-Height"] = "480";
                    await WriteBytesAsync(res, 200, "image/png", _pngBytes);
                }
                else
                {
                    await WriteBytesAsync(res, 404, "application/json", """{"error":"not found"}"""u8.ToArray());
                }
            }
            finally
            {
                res.Close();
            }
        }

        private static async Task WriteBytesAsync(HttpListenerResponse res, int code, string contentType, byte[] body)
        {
            res.StatusCode = code;
            res.ContentType = contentType;
            res.ContentLength64 = body.Length;
            await res.OutputStream.WriteAsync(body);
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            _loop.Wait(TimeSpan.FromSeconds(2));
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
