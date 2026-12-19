using System.Text.Json;
using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Unity.Project;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class DatasetIndexAndRetargetTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"sfm-dataset-tests-{Guid.NewGuid():N}");

    public DatasetIndexAndRetargetTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public async Task ReconstructRetargetCsproj_RewritesFrameworkAndNonBclReferences()
    {
        var workDir = Path.Combine(_temp, "work", "Assembly-CSharp");
        var finalDir = Path.Combine(_temp, "output", "Assembly-CSharp");
        var refDir = Path.Combine(_temp, "DummyDll");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(refDir);

        var csprojPath = Path.Combine(workDir, "Assembly-CSharp.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net472</TargetFramework>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="OldRef" />
                <Compile Include="KeepInMixedGroup.cs" />
              </ItemGroup>
              <ItemGroup>
                <Compile Include="KeepMe.cs" />
              </ItemGroup>
            </Project>
            """, TestContext.Current.CancellationToken);

        foreach (var dll in new[]
                 {
                     "Assembly-CSharp.dll",
                     "mscorlib.dll",
                     "netstandard.dll",
                     "System.dll",
                     "System.Core.dll",
                     "Mono.Security.dll",
                     "UnityEngine.CoreModule.dll",
                     "ThirdParty.Lib.dll",
                 })
        {
            await File.WriteAllBytesAsync(Path.Combine(refDir, dll), [0x4D, 0x5A], TestContext.Current.CancellationToken);
        }

        var result = await RunToolAsync(
            "reconstruct", "retarget-csproj",
            "--project", csprojPath,
            "--ref-dir", refDir,
            "--assembly", "Assembly-CSharp",
            "--hint-base-dir", finalDir);

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.StandardOutput);
        Assert.Equal(2, json.RootElement.GetProperty("referencesWritten").GetInt32());

        var doc = XDocument.Load(csprojPath);
        var root = doc.Root!;
        Assert.Equal("Library", root.Descendants("OutputType").Single().Value);
        Assert.Equal("net10.0", root.Descendants("TargetFramework").Single().Value);
        Assert.Equal("true", root.Descendants("AllowUnsafeBlocks").Single().Value);
        Assert.Equal(["KeepInMixedGroup.cs", "KeepMe.cs"], root.Descendants("Compile").Select(c => c.Attribute("Include")!.Value));

        var refs = root.Descendants("Reference").ToList();
        Assert.Equal(["ThirdParty.Lib", "UnityEngine.CoreModule"], refs.Select(r => r.Attribute("Include")!.Value));
        Assert.Equal("../../DummyDll/UnityEngine.CoreModule.dll", refs[1].Element("HintPath")!.Value);

        var missingRef = await RunToolAsync(
            "reconstruct", "retarget-csproj",
            "--project", csprojPath,
            "--ref-dir", Path.Combine(_temp, "missing-dir"));
        Assert.Equal(2, missingRef.ExitCode);
    }

    [Fact]
    public async Task ReconstructIl2CppIndex_BuildsReadableIndexWithFallbackStringsAndFts5()
    {
        var dataDir = Path.Combine(_temp, "il2cpp-data");
        Directory.CreateDirectory(dataDir);

        await File.WriteAllTextAsync(Path.Combine(dataDir, "dump.cs"), """
            // Image 0: mscorlib.dll - 0
            // Image 1: Assembly-CSharp.dll - 10

            // Namespace: Demo.Game
            public class PlayerController : MonoBehaviour // TypeDefIndex: 10
            {
            	// Fields
            	private int _hp; // 0x18
            	public static readonly string DefaultTag = "hero"; // 0x0
            	public const int MaxHp = 100; // 0x0

            	// Methods

            	// RVA: 0x1000 Offset: 0x400 VA: 0x180001000 Slot: 4
            	public void TakeDamage(int amount) { }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(Path.Combine(dataDir, "script.json"), """
            {
              "ScriptMethod": [
                {
                  "Address": 4096,
                  "Name": "Demo.Game.PlayerController$$TakeDamage",
                  "Signature": "void Demo_Game_PlayerController__TakeDamage (void* __this, int32_t amount, const MethodInfo* method);",
                  "TypeSignature": "vii"
                }
              ],
              "ScriptString": [],
              "ScriptMetadata": [
                {
                  "Address": 8192,
                  "Name": "Demo.Game.PlayerController_TypeInfo",
                  "Signature": "Demo_Game_PlayerController_c*"
                }
              ],
              "ScriptMetadataMethod": [
                {
                  "Address": 12288,
                  "Name": "Method$Demo.Game.PlayerController.TakeDamage()",
                  "MethodAddress": 4096
                }
              ],
              "Addresses": [4096, 4224]
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(Path.Combine(dataDir, "stringliteral.json"), """
            [
              { "address": "0x5000", "value": "DamageApplied" }
            ]
            """, TestContext.Current.CancellationToken);

        var dbPath = Path.Combine(dataDir, "il2cpp.sqlite");
        var result = await RunToolAsync("reconstruct", "il2cpp-index", "--input-dir", dataDir, "--output", dbPath);
        Assert.Equal(0, result.ExitCode);

        using var summary = JsonDocument.Parse(result.StandardOutput);
        Assert.Equal("0x180000000", summary.RootElement.GetProperty("imageBaseHex").GetString());
        Assert.Equal(1, summary.RootElement.GetProperty("types").GetInt32());
        Assert.Equal(3, summary.RootElement.GetProperty("fields").GetInt32());
        Assert.Equal(1, summary.RootElement.GetProperty("strings").GetInt32());

        using var index = new Il2CppIndex(dbPath);
        var typeRow = index.FindExactAssemblyType("Demo.Game.PlayerController");
        Assert.NotNull(typeRow);
        var fields = index.GetFields(typeRow.Value.Id);
        Assert.Equal(3, fields.Count);
        Assert.Contains(fields, f => f.Name == "_hp" && f.Offset == 0x18 && !f.IsStatic);
        Assert.Contains(fields, f => f.Name == "DefaultTag" && f.IsStatic && !f.IsConst);
        Assert.Contains(fields, f => f.Name == "MaxHp" && f.IsConst);

        var methods = index.GetDumpMethods(typeRow.Value.Id, includeRanges: true);
        var method = Assert.Single(methods);
        Assert.Equal(0x1000, method.Rva);
        Assert.Equal(0x180001000, method.Va);
        Assert.Equal(4096, method.RangeStartRva);
        Assert.Equal(4224, method.RangeEndRva);

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var ftsCmd = conn.CreateCommand();
        ftsCmd.CommandText = "SELECT s.value FROM fts_strings f JOIN strings s ON s.id = f.rowid WHERE fts_strings MATCH 'DamageApplied'";
        Assert.Equal("DamageApplied", (string?)ftsCmd.ExecuteScalar());
    }

    [Fact]
    public async Task UnityIndex_IndexesHierarchyScriptsPluginDllRefsAndShaders()
    {
        var dataDir = Path.Combine(_temp, "unity-data");
        var upRoot = Path.Combine(dataDir, "unity-project", "ExportedProject");
        var pcAssets = Path.Combine(dataDir, "primary-content", "Assets");

        Directory.CreateDirectory(Path.Combine(upRoot, "Assets", "Scenes"));
        Directory.CreateDirectory(Path.Combine(upRoot, "Assets", "Scripts", "Assembly-CSharp"));
        Directory.CreateDirectory(Path.Combine(upRoot, "Assets", "Plugins"));
        Directory.CreateDirectory(Path.Combine(pcAssets, "TagManager"));
        Directory.CreateDirectory(Path.Combine(pcAssets, "ResourceManager"));
        Directory.CreateDirectory(Path.Combine(pcAssets, "Shader"));

        const string csGuid = "11111111111111111111111111111111";
        const string dllGuid = "22222222222222222222222222222222";
        const string sceneGuid = "33333333333333333333333333333333";

        await File.WriteAllTextAsync(
            Path.Combine(upRoot, "Assets", "Scripts", "Assembly-CSharp", "Hero.cs"),
            "namespace Demo.Actors { public abstract partial class Hero { private struct Inner {} } }\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(upRoot, "Assets", "Scripts", "Assembly-CSharp", "Hero.cs.meta"),
            $"fileFormatVersion: 2\nguid: {csGuid}\n",
            TestContext.Current.CancellationToken);

        var pluginDllPath = Path.Combine(upRoot, "Assets", "Plugins", "ExternalPlugin.dll");
        CompileMinimalDll(pluginDllPath, "namespace Ext.Tools { public class ES3ReferenceMgr {} }");
        await File.WriteAllTextAsync(
            pluginDllPath + ".meta",
            $"fileFormatVersion: 2\nguid: {dllGuid}\n",
            TestContext.Current.CancellationToken);

        var es3FileId = UnityMonoScriptId.ComputeDllFileId("Ext.Tools", "ES3ReferenceMgr");
        var scenePath = Path.Combine(upRoot, "Assets", "Scenes", "Main.unity");
        await File.WriteAllTextAsync(scenePath, $$"""
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1 &100
            GameObject:
              m_Name: RootObj
              m_Layer: 8
              m_TagString: Player
              m_IsActive: 1
            --- !u!4 &101
            Transform:
              m_GameObject: {fileID: 100}
              m_Father: {fileID: 0}
            --- !u!1 &200
            GameObject:
              m_Name: ChildObj
              m_Layer: 8
              m_TagString: Untagged
              m_IsActive: 1
            --- !u!4 &201
            Transform:
              m_GameObject: {fileID: 200}
              m_Father: {fileID: 101}
            --- !u!114 &300
            MonoBehaviour:
              m_GameObject: {fileID: 200}
              m_Enabled: 1
              m_Script: {fileID: 11500000, guid: {{csGuid}}, type: 3}
              health: 42
            --- !u!114 &301
            MonoBehaviour:
              m_GameObject: {fileID: 100}
              m_Enabled: 1
              m_Script: {fileID: {{es3FileId}}, guid: {{dllGuid}}, type: 3}
              idRef:
                - {fileID: 11500000, guid: {{csGuid}}, type: 3}
            --- !u!23 &400
            MeshRenderer:
              m_GameObject: {fileID: 200}
              m_Enabled: 1
            --- !u!1 &500
            GameObject:
              m_Name: "BrokenYaml
              m_Layer: 0
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            scenePath + ".meta",
            $"fileFormatVersion: 2\nguid: {sceneGuid}\n",
            TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(
            Path.Combine(pcAssets, "TagManager", "TagManager.json"),
            """{"m_Layers": ["Default","","","","","","","", "Actors"]}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(pcAssets, "ResourceManager", "ResourceManager.json"),
            """{"m_Container": {"UI/Hud": {"m_Collection": "sharedassets0", "m_PathID": 77}}}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(pcAssets, "Shader", "CustomToon.json"),
            """
            {
              "m_ParsedForm": {
                "m_Name": "Custom/Toon",
                "m_FallbackName": "Diffuse",
                "m_SubShaders": [{}],
                "m_KeywordNames": ["_RIM_ON"],
                "m_PropInfo": { "m_Props": [{"m_Name": "_Color"}] },
                "m_Dependencies": []
              }
            }
            """,
            TestContext.Current.CancellationToken);

        var dbPath = Path.Combine(dataDir, "unity-assets.sqlite");
        var missingDbResult = await RunToolAsync(
            "unity", "index",
            "--data-dir", dataDir,
            "--output", dbPath,
            "--il2cpp-db", Path.Combine(_temp, "missing-il2cpp.sqlite"));
        Assert.Equal(2, missingDbResult.ExitCode);

        var result = await RunToolAsync("unity", "index", "--data-dir", dataDir, "--output", dbPath, "--no-il2cpp-db");
        Assert.Equal(0, result.ExitCode);

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT hierarchy_path, script_name, yaml_body FROM v_monobehaviours ORDER BY file_id";
            using var reader = cmd.ExecuteReader();

            Assert.True(reader.Read());
            Assert.Equal("RootObj/ChildObj", reader.GetString(0));
            Assert.Equal("Demo.Actors.Hero", reader.GetString(1));
            Assert.Contains("health: 42", reader.GetString(2));

            Assert.True(reader.Read());
            Assert.Equal("RootObj", reader.GetString(0));
            Assert.Equal("Ext.Tools.ES3ReferenceMgr", reader.GetString(1));
            Assert.Contains("# [truncated 1 lines;", reader.GetString(2));
        }

        using (var cmd = conn.CreateCommand())
        {
            // ES3ReferenceMgr's idRef subblock must not pollute asset_refs; only m_Script refs remain.
            cmd.CommandText = "SELECT COUNT(*) FROM v_refs";
            Assert.Equal(2L, (long)cmd.ExecuteScalar()!);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name, fallback_name, subshader_count FROM shaders";
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("Custom/Toon", reader.GetString(0));
            Assert.Equal("Diffuse", reader.GetString(1));
            Assert.Equal(1, reader.GetInt32(2));
        }
    }

    private static void CompileMinimalDll(string outputPath, string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(outputPath),
            [syntaxTree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emitResult = compilation.Emit(outputPath);
        Assert.True(emitResult.Success, string.Join('\n', emitResult.Diagnostics));
    }

    private static Task<BufferedCommandResult> RunToolAsync(params string[] args) =>
        Cli.Wrap("dotnet")
            .WithArguments([typeof(Program).Assembly.Location, .. args])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken)
            .Task;
}
