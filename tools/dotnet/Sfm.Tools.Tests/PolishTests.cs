using System.Text.Json;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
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
    public async Task ApplyVerifiesIlEquivalenceForValidRenamesCommentsAndEmptyPlan()
    {
        using var proj = new TempProject();
        var target = proj.WriteFile("Sample.cs", """
            using System;

            namespace Demo;

            public sealed class Box
            {
                public int count;
            }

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

            public sealed class GenericHolder<T>
            {
                public Func<int> MakeCounter(Box box, int num)
                {
                    int local0 = num + (box?.count ?? 0);
                    Box created = new Box { count = local0 };
                    return () => local0 + created.count;
                }
            }
            """);

        var planPath = proj.WriteFile("plan.json", """
            {
              "renames": [
                { "type": "Counter", "method": "Accumulate", "old": "num", "new": "delta" },
                { "type": "Counter", "method": "Accumulate", "old": "flag", "new": "isPositive" },
                { "type": "GenericHolder", "method": "MakeCounter", "old": "local0", "new": "count" }
              ],
              "comments": [
                { "target": "type", "type": "Counter", "summary": "Tracks cumulative positive totals." },
                { "target": "method", "type": "Counter", "method": "Accumulate", "summary": "Adds positive deltas to the running total." }
              ]
            }
            """);
        var outDir = Path.Combine(Path.GetTempPath(), "sfm-polish-out-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outPath = Path.Combine(outDir, "Polished.cs");

            var res = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", planPath, "--output", outPath);
            Assert.True(res.ExitCode == 0, $"polish apply failed ({res.ExitCode}): {res.StandardOutput}\n{res.StandardError}");

            using var doc = JsonDocument.Parse(res.StandardOutput);
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(3, doc.RootElement.GetProperty("appliedRenames").GetArrayLength());
            Assert.Equal(2, doc.RootElement.GetProperty("appliedComments").GetInt32());
            Assert.Empty(doc.RootElement.GetProperty("ilDiffs").EnumerateArray());
            Assert.True(File.Exists(outPath));
            var polished = await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken);
            Assert.Contains("int delta", polished);
            Assert.Contains("var isPositive", polished);
            Assert.Contains("int count = num + (box?.count ?? 0);", polished);
            Assert.Contains("Box created = new Box { count = count };", polished);
            Assert.Contains("return () => count + created.count;", polished);
            Assert.Contains("/// <summary>Tracks cumulative positive totals.</summary>", polished);

            // Empty plan should also pass cleanly and emit untouched source.
            var emptyPlanPath = proj.WriteFile("empty-plan.json", """{ "renames": [], "comments": [] }""");
            var emptyOutPath = Path.Combine(outDir, "Empty.cs");
            var emptyRes = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", emptyPlanPath, "--output", emptyOutPath);
            Assert.Equal(0, emptyRes.ExitCode);
            using var emptyDoc = JsonDocument.Parse(emptyRes.StandardOutput);
            Assert.True(emptyDoc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken),
                await File.ReadAllTextAsync(emptyOutPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, recursive: true);
        }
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
    public async Task ExportSelectsLatestPassedPreservesExistingPlansAndRemovesClearedPlan()
    {
        using var proj = new TempProject();
        var runsDir = Path.Combine(proj.Root, "runs");
        var outputDir = Path.Combine(proj.Root, "dataset");

        // Pre-existing migrated plan absent from runs/ must be preserved, while B.cs (cleared to empty in run-2) is deleted
        var keptMigratedPlan = proj.WriteFile("dataset/plans/Assembly-CSharp/Migrated/Kept.cs.json",
            """{ "renames": [{ "type": "Kept", "method": "M", "old": "x", "new": "value" }], "comments": [] }""");
        var clearedOldPlan = proj.WriteFile("dataset/plans/Assembly-CSharp/Dir/B.cs.json",
            """{ "renames": [{ "type": "B", "method": "M", "old": "y", "new": "oldY" }], "comments": [] }""");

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

        Assert.True(File.Exists(keptMigratedPlan));
        Assert.False(File.Exists(clearedOldPlan));
        var exportedA = Path.Combine(outputDir, "plans", "Assembly-CSharp", "Dir", "A.cs.json");
        Assert.True(File.Exists(exportedA));
        Assert.Contains("newName", await File.ReadAllTextAsync(exportedA, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(outputDir, "manifests")));
    }

    [Fact]
    public async Task PolishNormalizesUnsignedBclReferencesInDummyDlls()
    {
        using var proj = new TempProject();
        var dummyDir = Path.Combine(proj.Root, "DummyDll");
        Directory.CreateDirectory(dummyDir);

        // Emit a synthetic DummyDll referencing unsigned System, Version=0.0.0.0, PublicKeyToken=null (Il2CppDumper layout).
        var asm = new AssemblyDefinition("ExtLib", new Version(1, 0, 0, 0));
        var mod = new ModuleDefinition("ExtLib.dll");
        asm.Modules.Add(mod);
        var mscorlibRef = new AssemblyReference("mscorlib", new Version(0, 0, 0, 0));
        var systemRef = new AssemblyReference("System", new Version(0, 0, 0, 0));
        mod.AssemblyReferences.Add(mscorlibRef);
        mod.AssemblyReferences.Add(systemRef);

        var objRef = new TypeReference(mod, mscorlibRef, "System", "Object");
        var uriRef = new TypeReference(mod, systemRef, "System", "Uri");
        var helperType = new TypeDefinition("Ext", "UriHelper", TypeAttributes.Public | TypeAttributes.Class, objRef);
        var methodSig = MethodSignature.CreateStatic(uriRef.ToTypeSignature(isValueType: false));
        var method = new MethodDefinition("Make", MethodAttributes.Public | MethodAttributes.Static, methodSig);
        helperType.Methods.Add(method);
        mod.TopLevelTypes.Add(helperType);
        mod.Write(Path.Combine(dummyDir, "ExtLib.dll"));

        File.WriteAllText(proj.ProjectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="ExtLib">
                  <HintPath>DummyDll/ExtLib.dll</HintPath>
                </Reference>
              </ItemGroup>
            </Project>
            """);

        var target = proj.WriteFile("Consumer.cs", """
            using System;
            using Ext;

            namespace Demo
            {
                public sealed class Consumer
                {
                    public string ReadHost()
                    {
                        Uri u = UriHelper.Make();
                        return u.Host;
                    }
                }
            }
            """);
        var emptyPlan = proj.WriteFile("empty-plan.json", """{ "renames": [], "comments": [] }""");

        var polishRes = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", emptyPlan);
        Assert.Equal(0, polishRes.ExitCode);
        using var doc = JsonDocument.Parse(polishRes.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task ObfuscatedPrivateMembers_OptInRenamesWithIlEquivalence_AndBlocksUnsafeTargets()
    {
        using var proj = new TempProject();
        proj.WriteFile("UnityStubs.cs", """
            namespace UnityEngine
            {
                [System.AttributeUsage(System.AttributeTargets.Field)]
                public sealed class SerializeField : System.Attribute { }
            }
            """);
        proj.WriteFile("StringHolder.cs", """
            namespace Demo
            {
                public static class StringHolder
                {
                    public const string DynamicMethodName = "D7777";
                }
            }
            """);
        proj.WriteFile("PartialOther.cs", """
            namespace Demo
            {
                public partial class SplitType
                {
                    public int ReadSplit() => _97779;
                }
            }
            """);
        var splitFile = proj.WriteFile("PartialMain.cs", """
            namespace Demo
            {
                public partial class SplitType
                {
                    private int _97779 = 7;
                }
            }
            """);
        var target = proj.WriteFile("Obfuscated.cs", """
            using System;
            using System.Collections.Generic;
            using UnityEngine;

            namespace Demo
            {
                public sealed class ObfuscatedWorker
                {
                    private int _97779;
                    [SerializeField] private int _88777;
                    private int OOCDCDQQQC;
                    private int normalPrivateField;

                    public int Run(ObfuscatedWorker other, int input)
                    {
                        this._97779 += other._97779 + _88777 + normalPrivateField;
                        _ = nameof(OOCDCDQQQC);
                        var sum = ODDQQCQOCO(input);
                        foreach (var v in B7777(input))
                            sum += v;
                        return C7779<int>(sum);
                    }

                    private int ODDQQCQOCO(int seed)
                    {
                        Func<int, int> fn = x => x + seed + _97779;
                        return fn(1);
                    }

                    private IEnumerable<int> B7777(int B7777)
                    {
                        yield return B7777 + _97779;
                        yield return B7777 + 1;
                    }

                    private T C7779<T>(T value) => value;

                    private void D7777() { }
                }
            }
            """);

        var validPlan = proj.WriteFile("valid-plan.json", """
            {
              "renames": [
                { "type": "ObfuscatedWorker", "kind": "field", "old": "_97779", "new": "_counter" },
                { "type": "ObfuscatedWorker", "method": "ODDQQCQOCO", "parameterTypes": ["int"], "kind": "method", "old": "ODDQQCQOCO", "new": "ComputeWithLambda" },
                { "type": "ObfuscatedWorker", "method": "B7777", "parameterTypes": ["int"], "kind": "method", "old": "B7777", "new": "EnumerateValues" },
                { "type": "ObfuscatedWorker", "method": "B7777", "parameterTypes": ["int"], "kind": "parameter", "old": "B7777", "new": "startValue" },
                { "type": "ObfuscatedWorker", "method": "C7779", "parameterTypes": ["T"], "kind": "method", "old": "C7779", "new": "Identity" }
              ],
              "comments": [
                { "target": "method", "type": "ObfuscatedWorker", "method": "ComputeWithLambda", "parameterTypes": ["int"], "summary": "Computes shifted value via closure." }
              ]
            }
            """);

        // 1. Default mode (flag off): apply rejects private member renames (zero regression).
        var defaultApply = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", validPlan);
        Assert.Equal(1, defaultApply.ExitCode);
        using (var doc = JsonDocument.Parse(defaultApply.StandardOutput))
        {
            Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Contains(
                doc.RootElement.GetProperty("validationErrors").EnumerateArray().Select(e => e.GetString()!),
                e => e.Contains("Forbidden rename", StringComparison.Ordinal));
        }

        // 2. Opt-in apply renames field, lambda-bearing method, iterator method + same-line param, and generic method with 0 IL diffs.
        var outDir = Path.Combine(Path.GetTempPath(), "sfm-polish-obf-out-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outPath = Path.Combine(outDir, "Obfuscated.Polished.cs");
            var optApply = await RunPolish(
                "apply", "--project", proj.ProjectPath, "--target", target, "--plan", validPlan,
                "--output", outPath, "--rename-obfuscated-private-members");
            Assert.Equal(0, optApply.ExitCode);
            using (var doc = JsonDocument.Parse(optApply.StandardOutput))
            {
                Assert.True(doc.RootElement.GetProperty("passed").GetBoolean(), optApply.StandardOutput);
                Assert.Equal(5, doc.RootElement.GetProperty("appliedRenames").GetArrayLength());
                Assert.Equal(1, doc.RootElement.GetProperty("appliedComments").GetInt32());
                Assert.Empty(doc.RootElement.GetProperty("ilDiffs").EnumerateArray());
            }

            var polished = await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken);
            Assert.Contains("private int _counter;", polished);
            Assert.Contains("this._counter += other._counter", polished);
            Assert.Contains("ComputeWithLambda(input)", polished);
            Assert.Contains("EnumerateValues(int startValue)", polished);
            Assert.Contains("Identity<int>(sum)", polished);
            Assert.Contains("/// <summary>Computes shifted value via closure.</summary>", polished);
        }
        finally
        {
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, recursive: true);
        }

        // 3. Opt-in apply still rejects [SerializeField], nameof, string-literal, non-obfuscated, and multi-file partial targets.
        var unsafePlan = proj.WriteFile("unsafe-plan.json", """
            {
              "renames": [
                { "type": "ObfuscatedWorker", "kind": "field", "old": "_88777", "new": "_serializedRenamed" },
                { "type": "ObfuscatedWorker", "kind": "field", "old": "OOCDCDQQQC", "new": "_nameofRenamed" },
                { "type": "ObfuscatedWorker", "kind": "field", "old": "normalPrivateField", "new": "_cleanRenamed" },
                { "type": "ObfuscatedWorker", "kind": "method", "old": "D7777", "new": "DynamicRenamed" }
              ],
              "comments": []
            }
            """);
        var unsafeApply = await RunPolish(
            "apply", "--project", proj.ProjectPath, "--target", target, "--plan", unsafePlan,
            "--rename-obfuscated-private-members");
        Assert.Equal(1, unsafeApply.ExitCode);
        using (var doc = JsonDocument.Parse(unsafeApply.StandardOutput))
        {
            var errors = doc.RootElement.GetProperty("validationErrors").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Equal(4, errors.Count);
            Assert.Contains(errors, e => e.Contains("SerializeField", StringComparison.Ordinal));
            Assert.Contains(errors, e => e.Contains("nameof", StringComparison.Ordinal));
            Assert.Contains(errors, e => e.Contains("not an obfuscated identifier", StringComparison.Ordinal));
            Assert.Contains(errors, e => e.Contains("string literal", StringComparison.Ordinal));
        }

        var splitPlan = proj.WriteFile("split-plan.json", """
            {
              "renames": [
                { "type": "SplitType", "kind": "field", "old": "_97779", "new": "_value" }
              ],
              "comments": []
            }
            """);
        var splitApply = await RunPolish(
            "apply", "--project", proj.ProjectPath, "--target", splitFile, "--plan", splitPlan,
            "--rename-obfuscated-private-members");
        Assert.Equal(1, splitApply.ExitCode);
        using (var doc = JsonDocument.Parse(splitApply.StandardOutput))
        {
            Assert.Contains(
                doc.RootElement.GetProperty("validationErrors").EnumerateArray().Select(e => e.GetString()!),
                e => e.Contains("partial", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task MigrateKeepsValidPlansAndStashesStaleAndRemovedAssemblies()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), "sfm-polish-migrate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var reconstructedRoot = Path.Combine(tempRepo, "reconstructed");
            var asmDir = Path.Combine(reconstructedRoot, "Sample");
            Directory.CreateDirectory(asmDir);
            File.WriteAllText(Path.Combine(tempRepo, "game.yaml"), "game:\n  name: Demo\n");
            File.WriteAllText(Path.Combine(asmDir, "Sample.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(asmDir, "Valid.cs"), """
                namespace Demo;
                public sealed class Valid
                {
                    public int Run(int x)
                    {
                        int num = x + 1;
                        return num;
                    }
                }
                """);
            File.WriteAllText(Path.Combine(asmDir, "Changed.cs"), """
                namespace Demo;
                public sealed class Changed
                {
                    public int Run(int x) => x * 2;
                }
                """);

            var datasetDir = Path.Combine(tempRepo, "polished");
            var samplePlans = Path.Combine(datasetDir, "plans", "Sample");
            var removedPlans = Path.Combine(datasetDir, "plans", "RemovedAsm");
            Directory.CreateDirectory(samplePlans);
            Directory.CreateDirectory(removedPlans);

            File.WriteAllText(Path.Combine(samplePlans, "Valid.cs.json"), """
                {
                  "renames": [
                    { "type": "Valid", "method": "Run", "kind": "local", "old": "num", "new": "incremented" }
                  ],
                  "comments": []
                }
                """);
            File.WriteAllText(Path.Combine(samplePlans, "Changed.cs.json"), """
                {
                  "renames": [
                    { "type": "Changed", "method": "Run", "kind": "local", "old": "missingLocal", "new": "value" }
                  ],
                  "comments": []
                }
                """);
            File.WriteAllText(Path.Combine(samplePlans, "DeletedFile.cs.json"), """
                { "renames": [], "comments": [] }
                """);
            File.WriteAllText(Path.Combine(removedPlans, "Gone.cs.json"), """
                { "renames": [], "comments": [] }
                """);

            var dry = await RunPolish(
                "migrate", "--all", "--dry-run",
                "--repo-root", tempRepo,
                "--dataset", datasetDir,
                "--reconstructed-root", reconstructedRoot);
            Assert.Equal(0, dry.ExitCode);
            Assert.True(File.Exists(Path.Combine(samplePlans, "Changed.cs.json")));
            Assert.True(File.Exists(Path.Combine(removedPlans, "Gone.cs.json")));

            var run = await RunPolish(
                "migrate", "--all",
                "--repo-root", tempRepo,
                "--dataset", datasetDir,
                "--reconstructed-root", reconstructedRoot);
            Assert.Equal(0, run.ExitCode);

            using var doc = JsonDocument.Parse(run.StandardOutput);
            var assemblies = doc.RootElement.GetProperty("assemblies").EnumerateArray().ToList();
            Assert.Equal(2, assemblies.Count);

            var sampleReport = assemblies.Single(a => a.GetProperty("assembly").GetString() == "Sample");
            Assert.Equal(1, sampleReport.GetProperty("keptValid").GetInt32());
            Assert.Equal(1, sampleReport.GetProperty("stashedStale").GetInt32());
            Assert.Equal(1, sampleReport.GetProperty("deletedUpstream").GetInt32());

            var removedReport = assemblies.Single(a => a.GetProperty("assembly").GetString() == "RemovedAsm");
            Assert.Equal(1, removedReport.GetProperty("deletedUpstream").GetInt32());

            Assert.True(File.Exists(Path.Combine(samplePlans, "Valid.cs.json")));
            Assert.False(File.Exists(Path.Combine(samplePlans, "Changed.cs.json")));
            Assert.False(File.Exists(Path.Combine(samplePlans, "DeletedFile.cs.json")));
            Assert.False(Directory.Exists(removedPlans));
            Assert.True(File.Exists(Path.Combine(datasetDir, "stale", "Sample", "Changed.cs.json")));
            Assert.True(File.Exists(Path.Combine(datasetDir, "stale", "Sample", "DeletedFile.cs.json")));
            Assert.True(File.Exists(Path.Combine(datasetDir, "stale", "RemovedAsm", "Gone.cs.json")));
        }
        finally
        {
            if (Directory.Exists(tempRepo))
                Directory.Delete(tempRepo, recursive: true);
        }
    }
}
