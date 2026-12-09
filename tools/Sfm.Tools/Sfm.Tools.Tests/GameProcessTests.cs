using System.Globalization;
using CliWrap;
using CliWrap.Buffered;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Tests;

public sealed class GameProcessTests
{
    [Fact]
    public async Task RunningGameBlocksOnlyItsOwnProfileBeforeFilesAreReplaced()
    {
        var repo = Path.Combine(AppContext.BaseDirectory, $"game's profile-{Guid.NewGuid():N}");
        var active = Path.Combine(repo, "active");
        var other = Path.Combine(repo, "other");
        var output = Path.Combine(active, ".run");
        int? processId = null;
        try
        {
            Directory.CreateDirectory(output);
            Directory.CreateDirectory(other);
            Directory.CreateDirectory(Path.Combine(repo, "assets"));
            File.WriteAllText(Path.Combine(repo, "game.yaml"), "game:\n  exeName: DemoTestGame\n");
            File.WriteAllText(Path.Combine(repo, "assets/asset"), "source");
            File.WriteAllText(Path.Combine(output, "asset"), "running");
            const string yaml = """
                                layers:
                                  - name: assets
                                    root: /assets
                                    operations:
                                      - {mode: copy, path: /}
                                """;
            File.WriteAllText(Path.Combine(active, "profile.yaml"), yaml);
            File.WriteAllText(Path.Combine(other, "profile.yaml"), yaml);

            var path = await Cli.Wrap("wslpath").WithArguments(["-w", output])
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            var windowsOutput = path.StandardOutput.Trim().Replace("'", "''");
            var started = await Powershell($$"""
                                             $directory = '{{windowsOutput}}'
                                             $exe = Join-Path $directory 'DemoTestGame.exe'
                                             Copy-Item -LiteralPath "$env:SystemRoot\System32\ping.exe" -Destination $exe
                                             $created = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
                                                 CommandLine = "`"$exe`" -t 127.0.0.1"
                                                 CurrentDirectory = $directory
                                             }
                                             if ($created.ReturnValue -ne 0) {
                                                 throw "Win32_Process.Create failed with code $($created.ReturnValue)"
                                             }
                                             $created.ProcessId
                                             """);
            processId = int.Parse(started.StandardOutput.Trim(), CultureInfo.InvariantCulture);

            var otherResult = Path.Combine(repo, "other-sync.yaml");
            Assert.Equal(0, await Program.Main(["profile", "sync", other, "-o", otherResult]));
            Assert.Equal("source", File.ReadAllText(Path.Combine(other, ".run/asset")));
            AssertYamlResult(otherResult, "Synced", null);

            var statusResult = Path.Combine(repo, "active-status.yaml");
            Assert.Equal(0, await Program.Main(["profile", "status", active, "-o", statusResult]));
            AssertYamlResult(statusResult, "Running", processId);

            var activeSyncResult = Path.Combine(repo, "active-sync.yaml");
            Assert.NotEqual(0, await Program.Main(["profile", "sync", active, "-o", activeSyncResult]));
            Assert.Equal("running", File.ReadAllText(Path.Combine(output, "asset")));
            AssertYamlResult(activeSyncResult, "AlreadyRunning", processId);

            var activeRunResult = Path.Combine(repo, "active-run.yaml");
            Assert.NotEqual(0, await Program.Main(["profile", "run", active, "-o", activeRunResult]));
            AssertYamlResult(activeRunResult, "AlreadyRunning", processId);

            var stopResult = Path.Combine(repo, "active-stop.yaml");
            Assert.Equal(0, await Program.Main(["profile", "stop", active, "-o", stopResult]));
            AssertYamlResult(stopResult, "Stopped", processId);
            processId = null;

            var afterStopStatus = Path.Combine(repo, "active-status-after.yaml");
            Assert.Equal(0, await Program.Main(["profile", "status", active, "-o", afterStopStatus]));
            AssertYamlResult(afterStopStatus, "NotRunning", null);

            var idleStopResult = Path.Combine(repo, "active-stop-idle.yaml");
            Assert.Equal(0, await Program.Main(["profile", "stop", active, "-o", idleStopResult]));
            AssertYamlResult(idleStopResult, "NotRunning", null);
        }
        finally
        {
            if (processId is { } id)
            {
                await Powershell($$"""
                                   $process = Get-Process -Id {{id}} -ErrorAction SilentlyContinue
                                   if ($process) {
                                       Stop-Process -Id {{id}} -Force
                                       $process.WaitForExit()
                                   }
                                   exit 0
                                   """);
            }

            Directory.Delete(repo, true);
        }
    }

    private static void AssertYamlResult(string path, string expectedStatus, int? expectedPid)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(path)));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var status = ((YamlScalarNode)root[new YamlScalarNode("status")]).Value;
        var pidValue = ((YamlScalarNode)root[new YamlScalarNode("pid")]).Value;
        Assert.Equal(expectedStatus, status);
        if (expectedPid is { } pid)
        {
            Assert.Equal(pid.ToString(CultureInfo.InvariantCulture), pidValue);
        }
        else
        {
            Assert.True(string.IsNullOrEmpty(pidValue) || pidValue is "null" or "~");
        }
    }

    private async Task<BufferedCommandResult> Powershell(string command) =>
        await Cli.Wrap("powershell.exe")
            .WithArguments([
                "-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command",
                "$ErrorActionPreference = 'Stop'\n" + command,
            ])
            .ExecuteBufferedAsync();
}
