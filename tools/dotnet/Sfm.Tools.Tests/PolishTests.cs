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
        var outDir = Path.Combine(Path.GetTempPath(), "sfm-polish-out-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outPath = Path.Combine(outDir, "Polished.cs");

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

    [Fact]
    public async Task ApplyWithEmptyPlanFailsWhenBaselineDoesNotCompile()
    {
        using var proj = new TempProject();
        var target = proj.WriteFile("Broken.cs", """
            namespace Demo;

            public sealed class Broken
            {
                public int Read() => MissingIdentifier;
            }
            """);
        var emptyPlan = proj.WriteFile("empty-plan.json", """{ "renames": [], "comments": [] }""");

        var res = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", emptyPlan);
        Assert.Equal(1, res.ExitCode);

        using var doc = JsonDocument.Parse(res.StandardOutput);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        var errors = doc.RootElement.GetProperty("compileErrors").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains(errors, e => e.Contains("[before]", StringComparison.Ordinal) && e.Contains("CS0103", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PolishAndLowerNormalizeUnsignedBclReferencesInDummyDlls()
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
        using (var doc = JsonDocument.Parse(polishRes.StandardOutput))
        {
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        }

        var lowerOut = Path.Combine(Path.GetTempPath(), "sfm-lower-out-" + Guid.NewGuid().ToString("N"));
        try
        {
            var lowerRes = await Cli.Wrap("dotnet")
                .WithArguments([
                    typeof(Program).Assembly.Location,
                    "lower",
                    "--input", proj.Root,
                    "--output", lowerOut,
                    "--lang-version", "9.0",
                    "--assembly-name", "Sample",
                    "--dummy-dll-dir", dummyDir,
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
            Assert.True(lowerRes.ExitCode == 0, $"lower failed ({lowerRes.ExitCode}): {lowerRes.StandardOutput}\n{lowerRes.StandardError}");
            using var lowerDoc = JsonDocument.Parse(lowerRes.StandardOutput);
            Assert.True(lowerDoc.RootElement.GetProperty("passed").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(lowerOut))
                Directory.Delete(lowerOut, recursive: true);
        }
    }

    [Fact]
    public async Task PolishApplyRenamesCapturedLocalInGenericClassAndAllowsMemberBindingWithoutFalseShadowing()
    {
        using var proj = new TempProject();
        var target = proj.WriteFile("GenericHolder.cs", """
            using System;

            namespace Demo
            {
                public sealed class Box
                {
                    public int count;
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
            }
            """);

        var plan = proj.WriteFile("plan.json", """
            {
              "renames": [
                { "type": "GenericHolder", "method": "MakeCounter", "old": "local0", "new": "count" }
              ],
              "comments": []
            }
            """);

        var res = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", plan);
        Assert.True(res.ExitCode == 0, $"polish apply failed ({res.ExitCode}): {res.StandardOutput}\n{res.StandardError}");
        using var doc = JsonDocument.Parse(res.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("appliedRenames").GetArrayLength());
    }

    [Fact]
    public async Task LowerPrimaryConstructorPreservesGenericTypeParametersAndMultilineXmlDocIndent()
    {
        using var proj = new TempProject();
        proj.WriteFile("GenericPrimary.cs", """
            namespace Demo;

            /// <summary>
            /// Generic holder summary.
            /// </summary>
            public sealed class GenericPrimary<T>(T value)
            {
                private readonly T _value = value;
                public T Value => _value;
            }
            """);

        var lowerOut = Path.Combine(Path.GetTempPath(), "sfm-lower-gen-" + Guid.NewGuid().ToString("N"));
        try
        {
            var res = await Cli.Wrap("dotnet")
                .WithArguments([
                    typeof(Program).Assembly.Location,
                    "lower",
                    "--input", proj.Root,
                    "--output", lowerOut,
                    "--lang-version", "9.0",
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            Assert.True(res.ExitCode == 0, $"lower failed ({res.ExitCode}): {res.StandardOutput}\n{res.StandardError}");
            var lowered = await File.ReadAllTextAsync(Path.Combine(lowerOut, "GenericPrimary.cs"), TestContext.Current.CancellationToken);
            Assert.Contains("public sealed class GenericPrimary<T>", lowered);
            Assert.Contains("\t/// <summary>", lowered);
            Assert.Contains("\t/// Generic holder summary.", lowered);
            Assert.Contains("\t/// </summary>", lowered);
        }
        finally
        {
            if (Directory.Exists(lowerOut))
                Directory.Delete(lowerOut, recursive: true);
        }
    }

    [Fact]
    public async Task LowerPrimaryConstructorRewritesBaseConstructorArguments()
    {
        using var proj = new TempProject();
        proj.WriteFile("DerivedPrimary.cs", """
            namespace Demo;

            public class BaseItem
            {
                public readonly string Name;
                public BaseItem(string name) => Name = name;
            }

            public class DerivedItem(string name, int count) : BaseItem(name)
            {
                public int Count = count;
            }
            """);

        var lowerOut = Path.Combine(Path.GetTempPath(), "sfm-lower-base-" + Guid.NewGuid().ToString("N"));
        try
        {
            var res = await Cli.Wrap("dotnet")
                .WithArguments([
                    typeof(Program).Assembly.Location,
                    "lower",
                    "--input", proj.Root,
                    "--output", lowerOut,
                    "--lang-version", "9.0",
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            Assert.True(res.ExitCode == 0, $"lower failed ({res.ExitCode}): {res.StandardOutput}\n{res.StandardError}");
            var lowered = await File.ReadAllTextAsync(Path.Combine(lowerOut, "DerivedPrimary.cs"), TestContext.Current.CancellationToken);
            Assert.Contains("public class DerivedItem : BaseItem", lowered);
            Assert.Contains("public DerivedItem(string name, int count) : base(name)", lowered);
            Assert.Contains("Count = count;", lowered);
        }
        finally
        {
            if (Directory.Exists(lowerOut))
                Directory.Delete(lowerOut, recursive: true);
        }
    }

    [Fact]
    public async Task ExportRejectsEscapingTaskDirectoryAndDanglingSymlinkOutput()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "sfm-polish-export-safety-" + Guid.NewGuid().ToString("N"));
        var runsDir = Path.Combine(tempRoot, "runs");
        var runDir = Path.Combine(runsDir, "run-01");
        var taskDir = Path.Combine(runDir, "01-Foo");
        var outsideDir = Path.Combine(tempRoot, "outside");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(taskDir);
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllTextAsync(
            Path.Combine(outsideDir, "plan.json"),
            """{"renames":[],"comments":[]}""",
            TestContext.Current.CancellationToken);

        try
        {
            // 1. Escaping task.Directory in summary.json must be rejected.
            await File.WriteAllTextAsync(
                Path.Combine(runDir, "summary.json"),
                """
                {
                  "batchId": "run-01",
                  "assembly": "Assembly-CSharp",
                  "finishedAt": "2026-12-12T00:00:00Z",
                  "tasks": [
                    { "index": 0, "relativePath": "Foo.cs", "directory": "../../outside", "status": "passed" }
                  ]
                }
                """,
                TestContext.Current.CancellationToken);

            var escapeRes = await RunPolish("export", "--runs", runsDir, "--output", outDir);
            Assert.NotEqual(0, escapeRes.ExitCode);

            // 2. Dangling symlink at destination plan path must be rejected by PathSafety.
            await File.WriteAllTextAsync(
                Path.Combine(taskDir, "plan.json"),
                """{"renames":[],"comments":[{"target":"type","type":"Foo","name":"Foo","summary":"Demo."}]}""",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(runDir, "summary.json"),
                """
                {
                  "batchId": "run-01",
                  "assembly": "Assembly-CSharp",
                  "finishedAt": "2026-12-12T00:00:00Z",
                  "tasks": [
                    { "index": 0, "relativePath": "Foo.cs", "directory": "01-Foo", "status": "passed" }
                  ]
                }
                """,
                TestContext.Current.CancellationToken);

            var plansAsmDir = Path.Combine(outDir, "plans", "Assembly-CSharp");
            Directory.CreateDirectory(plansAsmDir);
            File.CreateSymbolicLink(
                Path.Combine(plansAsmDir, "Foo.cs.json"),
                Path.Combine(tempRoot, "nonexistent-target.json"));

            var danglingRes = await RunPolish("export", "--runs", runsDir, "--output", outDir);
            Assert.NotEqual(0, danglingRes.ExitCode);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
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

        // 1. Default mode (flag off): inspect hides private members and apply rejects them (zero regression).
        var defaultInspect = await RunPolish("inspect", "--project", proj.ProjectPath, "--target", target);
        Assert.Equal(0, defaultInspect.ExitCode);
        using (var doc = JsonDocument.Parse(defaultInspect.StandardOutput))
        {
            var kinds = doc.RootElement.GetProperty("symbols").EnumerateArray()
                .Select(s => s.GetProperty("kind").GetString())
                .ToList();
            Assert.DoesNotContain("field", kinds);
            Assert.DoesNotContain("method", kinds);
        }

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

        var defaultApply = await RunPolish("apply", "--project", proj.ProjectPath, "--target", target, "--plan", validPlan);
        Assert.Equal(1, defaultApply.ExitCode);
        using (var doc = JsonDocument.Parse(defaultApply.StandardOutput))
        {
            Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Contains(
                doc.RootElement.GetProperty("validationErrors").EnumerateArray().Select(e => e.GetString()!),
                e => e.Contains("Forbidden rename", StringComparison.Ordinal));
        }

        // 2. Opt-in inspect exposes eligible obfuscated private members and marks unsafe ones disallowed.
        var optInspect = await RunPolish(
            "inspect", "--project", proj.ProjectPath, "--target", target, "--rename-obfuscated-private-members");
        Assert.Equal(0, optInspect.ExitCode);
        using (var doc = JsonDocument.Parse(optInspect.StandardOutput))
        {
            var symbols = doc.RootElement.GetProperty("symbols").EnumerateArray().ToList();
            bool Allowed(string kind, string name) => symbols.Any(s =>
                s.GetProperty("kind").GetString() == kind &&
                s.GetProperty("name").GetString() == name &&
                s.GetProperty("renameAllowed").GetBoolean());
            bool Blocked(string kind, string name) => symbols.Any(s =>
                s.GetProperty("kind").GetString() == kind &&
                s.GetProperty("name").GetString() == name &&
                !s.GetProperty("renameAllowed").GetBoolean());

            Assert.True(Allowed("field", "_97779"));
            Assert.True(Allowed("method", "ODDQQCQOCO"));
            Assert.True(Allowed("method", "B7777"));
            Assert.True(Allowed("method", "C7779"));
            Assert.True(Blocked("field", "_88777"));      // [SerializeField]
            Assert.True(Blocked("field", "OOCDCDQQQC"));  // nameof(...)
            Assert.True(Blocked("method", "D7777"));      // string literal in StringHolder.cs
            Assert.DoesNotContain(symbols, s => s.GetProperty("name").GetString() == "normalPrivateField");
        }

        // 3. Opt-in apply renames field, lambda-bearing method, iterator method + same-line param, and generic method with 0 IL diffs.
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

        // 4. Opt-in apply still rejects [SerializeField], nameof, string-literal, non-obfuscated, and multi-file partial targets.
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
}
