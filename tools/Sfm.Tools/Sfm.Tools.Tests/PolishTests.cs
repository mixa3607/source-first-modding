using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class PolishTests
{
    private sealed class TempProject : IDisposable
    {
        public string Root { get; }
        public string ProjectPath { get; }

        public TempProject()
        {
            Root = Path.Combine(Path.GetTempPath(), "sfm-polish-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            ProjectPath = Path.Combine(Root, "Sample.csproj");

            File.WriteAllText(ProjectPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                  </PropertyGroup>
                </Project>
                """);
        }

        public string WriteFile(string relativePath, string content)
        {
            var full = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private static Task<BufferedCommandResult> RunPolish(params string[] args) =>
        Cli.Wrap("dotnet")
            .WithArguments([typeof(Program).Assembly.Location, "polish", .. args,])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken)
            .Task;

    [Fact]
    public async Task InspectReportsIncomingAndOutgoingNeighbors()
    {
        using var proj = new TempProject();
        var modelFile = proj.WriteFile("Models/Item.cs", """
            namespace Demo;

            public enum ItemKind
            {
                Key = 0,
                Consumable = 1,
            }

            public sealed class Item
            {
                public int Id;
                public ItemKind Kind;
            }
            """);
        proj.WriteFile("Services/Inventory.cs", """
            namespace Demo;

            public sealed class Inventory
            {
                public Item? Current;

                public int ReadId(Item num)
                {
                    var flag = num != null;
                    return flag ? num.Id : 0;
                }
            }
            """);

        var res = await RunPolish("inspect", "--project", proj.ProjectPath, "--target", modelFile);
        Assert.Equal(0, res.ExitCode);

        using var doc = JsonDocument.Parse(res.StandardOutput);
        var incoming = doc.RootElement.GetProperty("incomingNeighbors");
        Assert.Equal(1, incoming.GetArrayLength());
        Assert.Equal("Services/Inventory.cs", incoming[0].GetProperty("relativePath").GetString());
        Assert.True(incoming[0].GetProperty("referenceCount").GetInt32() >= 2);
    }

    [Fact]
    public async Task ApplyVerifiesIlEquivalenceForValidRenamesCommentsAndEmptyPlan()
    {
        using var proj = new TempProject();
        var target = proj.WriteFile("Sample.cs", """
            namespace Demo;

            public sealed class Counter
            {
                private int _total;

                public int Accumulate(int num)
                {
                    var flag = num > 0;
                    if (flag)
                        _total += num;
                    return _total;
                }
            }
            """);

        var planPath = proj.WriteFile("plan.json", """
            {
              "renames": [
                { "type": "Counter", "method": "Accumulate", "old": "num", "new": "delta" },
                { "type": "Counter", "method": "Accumulate", "old": "flag", "new": "isPositive" }
              ],
              "comments": [
                { "target": "type", "type": "Counter", "summary": "Tracks cumulative positive totals." },
                { "target": "method", "type": "Counter", "method": "Accumulate", "summary": "Adds positive deltas to the running total." }
              ]
            }
            """);
        var outPath = Path.Combine(proj.Root, "out", "Polished.cs");

        var res = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", planPath, "--output", outPath);
        Assert.Equal(0, res.ExitCode);

        using var doc = JsonDocument.Parse(res.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(2, doc.RootElement.GetProperty("appliedRenames").GetArrayLength());
        Assert.Equal(2, doc.RootElement.GetProperty("appliedComments").GetInt32());
        Assert.Empty(doc.RootElement.GetProperty("ilDiffs").EnumerateArray());
        Assert.True(File.Exists(outPath));
        var polished = await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken);
        Assert.Contains("int delta", polished);
        Assert.Contains("var isPositive", polished);
        Assert.Contains("/// <summary>Tracks cumulative positive totals.</summary>", polished);

        // Empty plan should also pass cleanly and emit untouched source.
        var emptyPlanPath = proj.WriteFile("empty-plan.json", """{ "renames": [], "comments": [] }""");
        var emptyOutPath = Path.Combine(proj.Root, "out", "Empty.cs");
        var emptyRes = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", emptyPlanPath, "--output", emptyOutPath);
        Assert.Equal(0, emptyRes.ExitCode);
        using var emptyDoc = JsonDocument.Parse(emptyRes.StandardOutput);
        Assert.True(emptyDoc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken),
            await File.ReadAllTextAsync(emptyOutPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ApplyRejectsForbiddenShadowingAndNamedArgRenamesWithoutWritingOutput()
    {
        using var proj = new TempProject();
        var target = proj.WriteFile("Target.cs", """
            namespace Demo;

            public sealed class Worker
            {
                private int _limit;

                public int Compute(int num)
                {
                    var text = _limit;
                    return text + num;
                }
            }
            """);
        proj.WriteFile("Caller.cs", """
            namespace Demo;

            public static class Caller
            {
                public static int Call(Worker w) => w.Compute(num: 5);
            }
            """);

        var badPlan = proj.WriteFile("bad.json", """
            {
              "renames": [
                { "type": "Worker", "method": "Compute", "old": "num", "new": "amount" },
                { "type": "Worker", "method": "Compute", "old": "text", "new": "_limit" }
              ],
              "comments": []
            }
            """);
        var outPath = Path.Combine(proj.Root, "out", "ShouldNotExist.cs");

        var res = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", badPlan, "--output", outPath);
        Assert.Equal(1, res.ExitCode);
        Assert.False(File.Exists(outPath));

        using var doc = JsonDocument.Parse(res.StandardOutput);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        var errors = doc.RootElement.GetProperty("validationErrors").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains(errors, e => e.Contains("named argument", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("Shadowing conflict", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ApplyBatchAppliesMultiplePlansAtomicallyInOneIlPass()
    {
        using var proj = new TempProject();
        var fileA = proj.WriteFile("A.cs", """
            namespace Demo;
            public sealed class A
            {
                public int Run(int x)
                {
                    var num = x + 1;
                    return num;
                }
            }
            """);
        var fileB = proj.WriteFile("Sub/B.cs", """
            namespace Demo;
            public sealed class B
            {
                public int Run(A a)
                {
                    var num = a.Run(2);
                    return num * 3;
                }
            }
            """);

        var plansDir = Path.Combine(proj.Root, "plans");
        proj.WriteFile("plans/A.cs.json", """
            {
              "renames": [{ "type": "A", "method": "Run", "old": "num", "new": "incremented" }],
              "comments": []
            }
            """);
        proj.WriteFile("plans/Sub/B.cs.json", """
            {
              "renames": [{ "type": "B", "method": "Run", "old": "num", "new": "baseValue" }],
              "comments": [{ "target": "type", "type": "B", "summary": "Scales A.Run results." }]
            }
            """);

        var res = await RunPolish("apply-batch", "--project", proj.ProjectPath, "--plans", plansDir);
        Assert.Equal(0, res.ExitCode);

        using var doc = JsonDocument.Parse(res.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(2, doc.RootElement.GetProperty("plansProcessed").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("filesModified").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("totalRenames").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("totalComments").GetInt32());
        Assert.Contains("var incremented", await File.ReadAllTextAsync(fileA, TestContext.Current.CancellationToken));
        Assert.Contains("var baseValue", await File.ReadAllTextAsync(fileB, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExportSelectsLatestPassedAndPrunesStalePlans()
    {
        using var proj = new TempProject();
        var runsDir = Path.Combine(proj.Root, "runs");
        var outputDir = Path.Combine(proj.Root, "dataset");

        // Stale plan that should be removed
        var stalePlan = proj.WriteFile("dataset/plans/Assembly-CSharp/Old/Stale.cs.json", """{ "renames": [], "comments": [] }""");

        // Older run with rename
        proj.WriteFile("runs/run-1/01-A/plan.json", """
            { "renames": [{ "type": "A", "method": "M", "old": "num", "new": "oldName" }], "comments": [] }
            """);
        proj.WriteFile("runs/run-1/summary.json", """
            {
              "batchId": "run-1",
              "startedAt": "2026-01-01T00:00:00Z",
              "finishedAt": "2026-01-01T00:01:00Z",
              "model": "test-model",
              "tasks": [
                { "index": 0, "relativePath": "Dir/A.cs", "primaryType": "Demo.A", "directory": "01-A", "status": "passed", "finishedAt": "2026-01-01T00:01:00Z" }
              ]
            }
            """);

        // Newer run updating A.cs and passing B.cs with an empty plan
        proj.WriteFile("runs/run-2/01-A/plan.json", """
            { "renames": [{ "type": "A", "method": "M", "old": "num", "new": "newName" }], "comments": [] }
            """);
        proj.WriteFile("runs/run-2/02-B/plan.json", """{ "renames": [], "comments": [] }""");
        proj.WriteFile("runs/run-2/summary.json", """
            {
              "batchId": "run-2",
              "startedAt": "2026-01-02T00:00:00Z",
              "finishedAt": "2026-01-02T00:01:00Z",
              "model": "test-model",
              "tasks": [
                { "index": 0, "relativePath": "Dir/A.cs", "primaryType": "Demo.A", "directory": "01-A", "status": "passed", "finishedAt": "2026-01-02T00:01:00Z" },
                { "index": 1, "relativePath": "Dir/B.cs", "primaryType": "Demo.B", "directory": "02-B", "status": "passed", "finishedAt": "2026-01-02T00:01:00Z" }
              ]
            }
            """);

        var res = await RunPolish("export", "--runs", runsDir, "--output", outputDir, "--repo-root", proj.Root);
        Assert.Equal(0, res.ExitCode);

        Assert.False(File.Exists(stalePlan));
        var exportedA = Path.Combine(outputDir, "plans", "Assembly-CSharp", "Dir", "A.cs.json");
        var exportedB = Path.Combine(outputDir, "plans", "Assembly-CSharp", "Dir", "B.cs.json");
        Assert.True(File.Exists(exportedA));
        Assert.False(File.Exists(exportedB));
        Assert.Contains("newName", await File.ReadAllTextAsync(exportedA, TestContext.Current.CancellationToken));

        using var manifest = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(outputDir, "manifests", "Assembly-CSharp.json"), TestContext.Current.CancellationToken));
        Assert.Equal(2, manifest.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(1, manifest.RootElement.GetProperty("withEditsCount").GetInt32());
    }
}
