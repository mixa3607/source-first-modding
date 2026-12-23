using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using AsmResolver.DotNet;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class ModRefsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"sfm-mods-test-{Guid.NewGuid():N}");

    public ModRefsTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task Sync_Mono_PacksPublicizedDeterministicNupkg_HarvestsPlanDocs_AndCleansOnlyOwnStalePackages()
    {
        WriteFile("game.yaml",
            """
            game:
              name: Test Game...
              version: "109098311+build42"
              scriptingBackend: mono
            datasets:
              managedDir: original/files/TestGame_Data/Managed
            """);

        var managedDir = Path.Combine(_tempRoot, "original", "files", "TestGame_Data", "Managed");
        Directory.CreateDirectory(managedDir);
        CompileAssembly(
            "Assembly-CSharp",
            """
            using System;
            using System.Runtime.CompilerServices;

            [assembly: IgnoresAccessChecksTo("SomeOtherDll")]

            namespace System.Runtime.CompilerServices
            {
                [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
                internal sealed class IgnoresAccessChecksToAttribute : Attribute
                {
                    public IgnoresAccessChecksToAttribute(string name) {}
                }

                internal static class IsExternalInit {}
            }

            namespace Demo
            {
                internal class HiddenHelper
                {
                    public const int Magic = 42;
                    private int _secret;
                    public int Score { get; private set; }
                    public event Action? Changed;

                    private int Compute(int x) => x + _secret + Magic;
                    private int Compute(int? x, int[,] grid) => (x ?? 0) + grid.Length;

                    public void Raise() => Changed?.Invoke();
                }

                public class Outer<T>
                {
                    public class Inner
                    {
                        public void Ping() {}
                    }
                }
            }
            """,
            Path.Combine(managedDir, "Assembly-CSharp.dll"));

        // BCL assembly in Managed/ must be excluded from ref/netstandard2.1/.
        CompileAssembly("System.Dummy", "public class Ignored {}", Path.Combine(managedDir, "System.Dummy.dll"));

        // Minimal BepInEx core assembly + XML doc.
        var coreDir = Path.Combine(_tempRoot, "extracted", "bepinex-libs", "output", "core");
        Directory.CreateDirectory(coreDir);
        CompileAssembly("BepInEx.Core", "namespace BepInEx { public class PluginMarker {} }", Path.Combine(coreDir, "BepInEx.Core.dll"));
        WriteFile("extracted/bepinex-libs/output/core/BepInEx.Core.xml", "<doc><assembly><name>BepInEx.Core</name></assembly><members /></doc>");

        // Polish plan with rename, nested generic type, nullable/multi-dim overload, and non-matching overload.
        WriteFile("extracted/polished-cs/plans/Assembly-CSharp/Demo/HiddenHelper.cs.json",
            """
            {
              "renames": [
                { "type": "HiddenHelper", "kind": "field", "old": "_secret", "new": "secretOffset" }
              ],
              "comments": [
                { "target": "type", "type": "HiddenHelper", "name": "HiddenHelper", "summary": "Demo helper type." },
                { "target": "field", "type": "HiddenHelper", "name": "secretOffset", "summary": "Private secret offset." },
                { "target": "method", "type": "HiddenHelper", "method": "Compute", "parameterTypes": ["int"], "summary": "Computes total." },
                { "target": "method", "type": "HiddenHelper", "method": "Compute", "parameterTypes": ["int?", "int[,]"], "summary": "Computes grid total." },
                { "target": "method", "type": "HiddenHelper", "method": "Compute", "parameterTypes": ["string"], "summary": "Non-existent overload must not attach." },
                { "target": "type", "type": "Outer<T>.Inner", "name": "Outer<T>.Inner", "summary": "Nested inner type." }
              ]
            }
            """);

        var modDir = Path.Combine(_tempRoot, "mods", "mixa3607--SfmMods");
        var refsDir = Path.Combine(modDir, "refs");
        Directory.CreateDirectory(Path.Combine(modDir, "src"));
        Directory.CreateDirectory(refsDir);

        // Stale package for the same ID should be deleted; unrelated files must survive.
        var stalePkg = Path.Combine(refsDir, "Sfm.GameRefs.TestGame.0.0.1-sfm00000000.nupkg");
        var unrelatedPkg = Path.Combine(refsDir, "Other.Package.1.0.0.nupkg");
        File.WriteAllText(stalePkg, "stale");
        File.WriteAllText(unrelatedPkg, "keep");

        var run1 = await RunToolAsync("mods", "sync");
        Assert.True(run1.ExitCode == 0, run1.StandardError + "\n" + run1.StandardOutput);

        using var doc1 = JsonDocument.Parse(run1.StandardOutput);
        var root1 = doc1.RootElement;
        Assert.Equal("Sfm.GameRefs.TestGame", root1.GetProperty("packageId").GetString());
        var pkgVersion = root1.GetProperty("packageVersion").GetString()!;
        Assert.StartsWith("0.0.109098311-sfm", pkgVersion, StringComparison.Ordinal);
        Assert.DoesNotContain("-sfm.", pkgVersion, StringComparison.Ordinal);

        var nupkgPath = Path.Combine(refsDir, $"Sfm.GameRefs.TestGame.{pkgVersion}.nupkg");
        Assert.True(File.Exists(nupkgPath));
        Assert.False(File.Exists(stalePkg));
        Assert.True(File.Exists(unrelatedPkg));

        var hash1 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(nupkgPath)));

        // Re-running sync must be byte-for-byte deterministic.
        var run2 = await RunToolAsync("mods", "sync");
        Assert.Equal(0, run2.ExitCode);
        var hash2 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(nupkgPath)));
        Assert.Equal(hash1, hash2);

        // Inspect Game.props.
        var gameProps = File.ReadAllText(Path.Combine(modDir, "src", "Build", "Game.props"));
        Assert.Contains("<ScriptingBackend>mono</ScriptingBackend>", gameProps);
        Assert.Contains("<GameRefsPackageId>Sfm.GameRefs.TestGame</GameRefsPackageId>", gameProps);
        Assert.Contains($"<GameRefsPackageVersion>{pkgVersion}</GameRefsPackageVersion>", gameProps);

        // Inspect .nupkg contents.
        using var zip = ZipFile.OpenRead(nupkgPath);
        Assert.Null(zip.GetEntry("ref/netstandard2.1/System.Dummy.dll"));
        Assert.NotNull(zip.GetEntry("ref/netstandard2.1/BepInEx.Core.dll"));
        Assert.NotNull(zip.GetEntry("ref/netstandard2.1/BepInEx.Core.xml"));
        var ignoresProps = ReadZipText(zip, "build/Sfm.GameRefs.TestGame.props");
        Assert.Contains("IgnoresAccessChecksToAttribute", ignoresProps);
        Assert.Contains("<_Parameter1>Assembly-CSharp</_Parameter1>", ignoresProps);
        var ignoresTargets = ReadZipText(zip, "build/Sfm.GameRefs.TestGame.targets");
        Assert.DoesNotContain("DesignTimeBuild", ignoresTargets);
        var ignoresCs = ReadZipText(zip, "build/Sfm.IgnoresAccessChecksToAttribute.g.cs");
        Assert.Contains("internal sealed class IgnoresAccessChecksToAttribute", ignoresCs);

        // Inspect stripped + publicized Assembly-CSharp.dll.
        var strippedBytes = ReadZipBytes(zip, "ref/netstandard2.1/Assembly-CSharp.dll");
        var module = ModuleDefinition.FromBytes(strippedBytes);
        Assert.Contains(module.Assembly!.CustomAttributes,
            a => a.Constructor?.DeclaringType?.FullName == "System.Runtime.CompilerServices.ReferenceAssemblyAttribute");
        // IgnoresAccessChecksToAttribute and its assembly attribute must be stripped from game DLLs too.
        Assert.DoesNotContain(module.TopLevelTypes, t => t.Name == "IgnoresAccessChecksToAttribute");
        Assert.DoesNotContain(module.Assembly.CustomAttributes,
            a => a.Constructor?.DeclaringType?.FullName == "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute");
        // Internal compiler polyfill in System.Runtime.CompilerServices must NOT be publicized.
        Assert.False(module.TopLevelTypes.Single(t => t.FullName == "System.Runtime.CompilerServices.IsExternalInit").IsPublic);

        var helper = module.TopLevelTypes.Single(t => t.FullName == "Demo.HiddenHelper");
        Assert.True(helper.IsPublic);
        Assert.True(helper.Fields.Single(f => f.Name == "_secret").IsPublic);
        Assert.False(helper.Fields.Single(f => f.Name == "Changed").IsPublic); // event backing field stays non-public
        Assert.True(helper.Properties.Single(p => p.Name == "Score").SetMethod!.IsPublic); // { get; private set; } IS publicized
        var compute = helper.Methods.Single(m => m.Name == "Compute" && m.Parameters.Count == 1);
        Assert.True(compute.IsPublic);
        Assert.Null(compute.CilMethodBody);

        // Inspect harvested XML docs.
        var xmlDoc = XDocument.Parse(ReadZipText(zip, "ref/netstandard2.1/Assembly-CSharp.xml"));
        var memberIds = xmlDoc.Descendants("member").Select(m => m.Attribute("name")?.Value).ToHashSet();
        Assert.Contains("T:Demo.HiddenHelper", memberIds);
        Assert.Contains("F:Demo.HiddenHelper._secret", memberIds);
        Assert.Contains("M:Demo.HiddenHelper.Compute(System.Int32)", memberIds);
        Assert.Contains("M:Demo.HiddenHelper.Compute(System.Nullable{System.Int32},System.Int32[0:,0:])", memberIds);
        Assert.Contains("T:Demo.Outer`1.Inner", memberIds);
        Assert.DoesNotContain("T:Demo.Outer`1", memberIds); // Outer<T>.Inner must NOT attach to Outer<T>
        Assert.Equal(5, memberIds.Count); // Non-existent string overload was NOT attached
    }

    [Fact]
    public async Task Sync_Mono_FailsWhenManagedDirMissing()
    {
        WriteFile("game.yaml",
            """
            game:
              name: MissingManaged
              version: "1.0.0"
              scriptingBackend: mono
            """);

        Directory.CreateDirectory(Path.Combine(_tempRoot, "mods", "mixa3607--SfmMods", "src"));
        var run = await RunToolAsync("mods", "sync");
        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("datasets.managedDir", run.StandardError);
    }

    [Fact]
    public async Task Sync_Il2Cpp_StripsNativePointersAndNoiseAttributes_AndMapsFieldCommentsToProperties()
    {
        WriteFile("game.yaml",
            """
            game:
              name: My IL2CPP Game
              version: "1.2"
              scriptingBackend: il2cpp
            """);

        var interopDir = Path.Combine(_tempRoot, "extracted", "bepinex-libs", "output", "interop");
        var coreDir = Path.Combine(_tempRoot, "extracted", "bepinex-libs", "output", "core");
        Directory.CreateDirectory(interopDir);
        Directory.CreateDirectory(coreDir);

        CompileAssembly(
            "Assembly-CSharp",
            """
            using System;

            [AttributeUsage(AttributeTargets.All)]
            public sealed class CallerCountAttribute : Attribute
            {
                public CallerCountAttribute(int count) {}
            }

            public class Player
            {
                private static readonly IntPtr NativeFieldInfoPtr_health;
                private static readonly IntPtr NativeMethodInfoPtr_TakeDamage;

                public float health { get; set; }

                [CallerCount(3)]
                public void TakeDamage(float amount)
                {
                    if (NativeFieldInfoPtr_health == NativeMethodInfoPtr_TakeDamage)
                        health -= amount;
                }
            }
            """,
            Path.Combine(interopDir, "Assembly-CSharp.dll"));

        CompileAssembly("BepInEx.Unity.IL2CPP", "namespace BepInEx.Unity.IL2CPP { public class BasePlugin {} }", Path.Combine(coreDir, "BepInEx.Unity.IL2CPP.dll"));

        WriteFile("extracted/polished-cs/plans/Assembly-CSharp/Player.cs.json",
            """
            {
              "renames": [],
              "comments": [
                { "target": "type", "type": "Player", "name": "Player", "summary": "Main player entity." },
                { "target": "field", "type": "Player", "name": "health", "summary": "Current player HP." }
              ]
            }
            """);

        var modDir = Path.Combine(_tempRoot, "mods", "mixa3607--SfmMods");
        Directory.CreateDirectory(Path.Combine(modDir, "src"));

        var run = await RunToolAsync("mods", "sync");
        Assert.True(run.ExitCode == 0, run.StandardError + "\n" + run.StandardOutput);

        using var doc = JsonDocument.Parse(run.StandardOutput);
        var pkgVersion = doc.RootElement.GetProperty("packageVersion").GetString()!;
        Assert.StartsWith("1.2.0-sfm", pkgVersion, StringComparison.Ordinal);

        var nupkgPath = Path.Combine(modDir, "refs", $"Sfm.GameRefs.MyIL2CPPGame.{pkgVersion}.nupkg");
        using var zip = ZipFile.OpenRead(nupkgPath);
        Assert.Null(zip.GetEntry("build/Sfm.GameRefs.MyIL2CPPGame.props"));

        var module = ModuleDefinition.FromBytes(ReadZipBytes(zip, "ref/net6.0/Assembly-CSharp.dll"));
        var player = module.TopLevelTypes.Single(t => t.FullName == "Player");
        Assert.DoesNotContain(player.Fields, f => f.Name?.Value.StartsWith("Native", StringComparison.Ordinal) == true);
        var takeDamage = player.Methods.Single(m => m.Name == "TakeDamage");
        Assert.Null(takeDamage.CilMethodBody);
        Assert.DoesNotContain(takeDamage.CustomAttributes, a => a.Constructor?.DeclaringType?.Name == "CallerCountAttribute");

        var xmlDoc = XDocument.Parse(ReadZipText(zip, "ref/net6.0/Assembly-CSharp.xml"));
        var memberIds = xmlDoc.Descendants("member").Select(m => m.Attribute("name")?.Value).ToHashSet();
        Assert.Contains("T:Player", memberIds);
        Assert.Contains("P:Player.health", memberIds);
    }

    private void WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_tempRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    private static void CompileAssembly(string assemblyName, string source, string outputPath)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
        };

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree,],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var result = compilation.Emit(outputPath);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    private static byte[] ReadZipBytes(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ReadZipText(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private Task<BufferedCommandResult> RunToolAsync(params string[] args) =>
        Cli.Wrap("dotnet")
            .WithWorkingDirectory(_tempRoot)
            .WithArguments([typeof(Program).Assembly.Location, .. args,])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
}
