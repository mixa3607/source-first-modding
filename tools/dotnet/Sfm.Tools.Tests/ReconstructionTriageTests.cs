using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class ReconstructionTriageTests
{
    [Fact]
    public async Task TriageCombinesCompileErrorsArtifactsAndRecoveryReportIntoTiers()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sfm-triage-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, ".git"));
            File.WriteAllText(
                Path.Combine(tempRoot, "game.yaml"),
                "game:\n  scriptingBackend: mono\n");

            var projDir = Path.Combine(tempRoot, "proj");
            Directory.CreateDirectory(projDir);
            var csprojPath = Path.Combine(projDir, "SampleAsm.csproj");
            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <AssemblyName>SampleAsm</AssemblyName>
                    <TargetFramework>net472</TargetFramework>
                    <LangVersion>14.0</LangVersion>
                  </PropertyGroup>
                </Project>
                """);

            // Tier 1: hard compile error (CS0029)
            File.WriteAllText(Path.Combine(projDir, "Broken.cs"), """
                namespace Demo;
                public class Broken
                {
                    public int Run() { string x = 123; return 0; }
                }
                """);

            // Tier 1 via recovery-report.json nested state machine rollup (NativeExceptionHandler)
            File.WriteAllText(Path.Combine(projDir, "MissingTryCatch.cs"), """
                namespace Demo;
                public class MissingTryCatch
                {
                    public void Work() { }
                }
                """);

            // Tier 2: compiles cleanly, only goto IL_ artifact
            File.WriteAllText(Path.Combine(projDir, "GotoOnly.cs"), """
                namespace Demo;
                public class GotoOnly
                {
                    public int Loop(int n)
                    {
                        if (n > 0) goto IL_0001;
                        return 0;
                    IL_0001:
                        return n;
                    }
                }
                """);

            // Tier 3: completely clean class
            File.WriteAllText(Path.Combine(projDir, "CleanClass.cs"), """
                namespace Demo;
                public class CleanClass
                {
                    public int Add(int a, int b) => a + b;
                }
                """);

            // Non-reconstructable pure enum (should be skipped by default)
            File.WriteAllText(Path.Combine(projDir, "SampleEnum.cs"), """
                namespace Demo;
                public enum SampleEnum { A, B }
                """);

            var reportPath = Path.Combine(tempRoot, "recovery-report.json");
            File.WriteAllText(reportPath, """
                {
                  "schemaVersion": 1,
                  "flaggedMethods": [
                    {
                      "assembly": "SampleAsm.dll",
                      "type": "Demo.MissingTryCatch+<Work>d__1",
                      "method": "MoveNext",
                      "status": "ok",
                      "stackImbalance": false,
                      "hasNativeEhHandler": true,
                      "issues": [
                        { "code": "NativeExceptionHandler", "detail": "UNW_FLAG_EHANDLER" },
                        { "code": "UninitializedLocalRead", "detail": "local_1" }
                      ]
                    }
                  ]
                }
                """);

            var result = await Cli.Wrap("dotnet")
                .WithArguments([
                    typeof(Program).Assembly.Location,
                    "reconstruct", "triage",
                    "--assembly", "SampleAsm",
                    "--project", csprojPath,
                    "--recovery-report", reportPath,
                    "--repo-root", tempRoot,
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            Assert.Equal(0, result.ExitCode);

            using var doc = JsonDocument.Parse(result.StandardOutput);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("recoveryReportUsed").GetBoolean());

            var summary = root.GetProperty("summary");
            Assert.Equal(5, summary.GetProperty("totalFiles").GetInt32());
            Assert.Equal(1, summary.GetProperty("nonReconstructableSkipped").GetInt32());
            Assert.Equal(2, summary.GetProperty("tier1Critical").GetInt32());
            Assert.Equal(1, summary.GetProperty("tier2High").GetInt32());
            Assert.Equal(1, summary.GetProperty("tier3Clean").GetInt32());

            var tier1 = root.GetProperty("recommendedTypes").GetProperty("tier1")
                .EnumerateArray().Select(e => e.GetString()).ToArray();
            var tier2 = root.GetProperty("recommendedTypes").GetProperty("tier2")
                .EnumerateArray().Select(e => e.GetString()).ToArray();

            Assert.Contains("Demo.Broken", tier1);
            Assert.Contains("Demo.MissingTryCatch", tier1);
            Assert.Equal(["Demo.GotoOnly",], tier2);
            Assert.DoesNotContain("Demo.CleanClass", tier1);
            Assert.DoesNotContain("Demo.CleanClass", tier2);
            Assert.DoesNotContain("Demo.SampleEnum", tier1);
            Assert.DoesNotContain("Demo.SampleEnum", tier2);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
