using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityToolsTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-unity-").FullName;

    public void Dispose() => Directory.Delete(_temp, true);

    [Fact]
    public async Task LowerRewritesModernSyntaxByTargetVersionWhilePreservingXmlDocs()
    {
        var inputDir = Path.Combine(_temp, "in");
        var output8Dir = Path.Combine(_temp, "out-8");
        var output10Dir = Path.Combine(_temp, "out-10");
        Directory.CreateDirectory(inputDir);

        await File.WriteAllTextAsync(Path.Combine(inputDir, "Sample.cs"), """
            using System;

            namespace Demo.Sample;

            /// <summary>Primary-constructor sample with C# 14 field property.</summary>
            public sealed class Widget(int id)
            {
                private readonly int _id = id;

                /// <summary>Gets or sets the label.</summary>
                public string Label
                {
                    get => field;
                    set => field = value;
                }
            }
            """, TestContext.Current.CancellationToken);

        var result8 = await Cli.Wrap("dotnet")
            .WithArguments([
                typeof(Program).Assembly.Location,
                "lower",
                "--input",
                inputDir,
                "--output",
                output8Dir,
                "--lang-version",
                "8.0",
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result8.ExitCode);
        using var doc8 = JsonDocument.Parse(result8.StandardOutput);
        Assert.True(doc8.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal("8.0", doc8.RootElement.GetProperty("targetLanguageVersion").GetString());
        Assert.Equal(0, doc8.RootElement.GetProperty("syntaxErrors").GetInt32());

        var lowered8 = await File.ReadAllTextAsync(Path.Combine(output8Dir, "Sample.cs"), TestContext.Current.CancellationToken);
        Assert.Contains("namespace Demo.Sample\n{", lowered8.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("public Widget(int id)", lowered8, StringComparison.Ordinal);
        Assert.Contains("public string Label { get; set; }", lowered8, StringComparison.Ordinal);
        Assert.Contains("/// <summary>Primary-constructor sample with C# 14 field property.</summary>", lowered8, StringComparison.Ordinal);
        Assert.Contains("/// <summary>Gets or sets the label.</summary>", lowered8, StringComparison.Ordinal);

        // Targeting C# 10.0 must preserve file-scoped namespaces while still lowering C# 12/14 features.
        var result10 = await Cli.Wrap("dotnet")
            .WithArguments([
                typeof(Program).Assembly.Location,
                "lower",
                "--input",
                inputDir,
                "--output",
                output10Dir,
                "--lang-version",
                "10.0",
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result10.ExitCode);
        var lowered10 = await File.ReadAllTextAsync(Path.Combine(output10Dir, "Sample.cs"), TestContext.Current.CancellationToken);
        Assert.Contains("namespace Demo.Sample;", lowered10, StringComparison.Ordinal);
        Assert.Contains("public Widget(int id)", lowered10, StringComparison.Ordinal);
        Assert.Contains("public string Label { get; set; }", lowered10, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebindRespectsDryRunRebindsDllScriptsAndIsIdempotent()
    {
        var projectDir = Path.Combine(_temp, "rebind-project");
        var pluginsDir = Path.Combine(projectDir, "Assets", "Plugins");
        var scriptsDir = Path.Combine(projectDir, "Assets", "ThirdParty", "SampleLib");
        var scenesDir = Path.Combine(projectDir, "Assets", "Scenes");
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(scriptsDir);
        Directory.CreateDirectory(scenesDir);

        const string dllGuid = "11111111111111111111111111111111";
        const string widgetGuid = "22222222222222222222222222222222";
        const string partialExtraGuid = "33333333333333333333333333333333";

        var dllMetaPath = Path.Combine(pluginsDir, "SampleLib.dll.meta");
        await File.WriteAllTextAsync(dllMetaPath, $"fileFormatVersion: 2\nguid: {dllGuid}\n", TestContext.Current.CancellationToken);

        // Two partial files declaring the same class: Widget.cs must win over Widget.Extra.cs
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.Extra.cs"), """
            namespace Demo.Sub
            {
                public partial class Widget { }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.Extra.cs.meta"), $"fileFormatVersion: 2\nguid: {partialExtraGuid}\n", TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.cs"), """
            namespace Demo.Sub;

            public partial class Widget { }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.cs.meta"), $"fileFormatVersion: 2\nguid: {widgetGuid}\n", TestContext.Current.CancellationToken);

        // Expected Unity DLL MonoScript fileID = int32_le(MD4(uint32_le(115) + "Demo.Sub" + "Widget")[0..4])
        const int widgetFileId = 778011167;
        const int missingFileId = -123456789;

        var prefabPath = Path.Combine(scenesDir, "Test.prefab");
        var originalPrefab = $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: {{widgetFileId}}, guid: {{dllGuid}}, type: 3}
            --- !u!114 &2
            MonoBehaviour:
              m_Script: {fileID: {{missingFileId}}, guid: {{dllGuid}}, type: 3}
            """;
        await File.WriteAllTextAsync(prefabPath, originalPrefab, TestContext.Current.CancellationToken);

        // 1. --dry-run + --fail-on-unresolved must report 1 remapped, 1 unresolved, exit 1, and NOT mutate disk
        var dry = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath,
            "--dry-run",
            "--fail-on-unresolved");
        Assert.Equal(1, dry.ExitCode);
        using (var doc = JsonDocument.Parse(dry.StandardOutput))
        {
            Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("filesModified").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("scriptsRemapped").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("scriptsUnresolved").GetInt32());
        }

        Assert.Equal(originalPrefab, await File.ReadAllTextAsync(prefabPath, TestContext.Current.CancellationToken));

        // 2. Apply without --fail-on-unresolved rewrites the matched script to Widget.cs GUID (not Widget.Extra.cs)
        var apply = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath);
        Assert.Equal(0, apply.ExitCode);
        var updatedPrefab = await File.ReadAllTextAsync(prefabPath, TestContext.Current.CancellationToken);
        Assert.Contains($"{{fileID: 11500000, guid: {widgetGuid}, type: 3}}", updatedPrefab, StringComparison.Ordinal);
        Assert.Contains($"{{fileID: {missingFileId}, guid: {dllGuid}, type: 3}}", updatedPrefab, StringComparison.Ordinal);

        // 3. Second run must be idempotent (0 files modified, 0 scripts remapped)
        var second = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath);
        Assert.Equal(0, second.ExitCode);
        using (var doc = JsonDocument.Parse(second.StandardOutput))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("filesModified").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("scriptsRemapped").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("scriptsUnresolved").GetInt32());
        }
    }

    [Fact]
    public async Task RebindIndexesPreprocessorGuardedPackageScripts()
    {
        var projectDir = Path.Combine(_temp, "rebind-guarded");
        var pluginsDir = Path.Combine(projectDir, "Assets", "Plugins");
        var pkgDir = Path.Combine(projectDir, "Library", "PackageCache", "com.demo.pkg@1.0.0", "Runtime");
        var scenesDir = Path.Combine(projectDir, "Assets", "Scenes");
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(pkgDir);
        Directory.CreateDirectory(scenesDir);

        const string dllGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string guardedGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const int widgetFileId = 778011167; // Demo.Sub.Widget

        var dllMetaPath = Path.Combine(pluginsDir, "SampleLib.dll.meta");
        await File.WriteAllTextAsync(dllMetaPath, $"fileFormatVersion: 2\nguid: {dllGuid}\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "Widget.cs"), """
            #if PACKAGE_DOCS_GENERATION || UNITY_INPUT_SYSTEM_ENABLE_UI
            namespace Demo.Sub
            {
                public class Widget { }
            }
            #endif
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "Widget.cs.meta"), $"fileFormatVersion: 2\nguid: {guardedGuid}\n", TestContext.Current.CancellationToken);

        var prefabPath = Path.Combine(scenesDir, "Guarded.prefab");
        await File.WriteAllTextAsync(prefabPath, $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: {{widgetFileId}}, guid: {{dllGuid}}, type: 3}
            """, TestContext.Current.CancellationToken);

        var apply = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath,
            "--fail-on-unresolved");
        Assert.Equal(0, apply.ExitCode);
        var updated = await File.ReadAllTextAsync(prefabPath, TestContext.Current.CancellationToken);
        Assert.Contains($"{{fileID: 11500000, guid: {guardedGuid}, type: 3}}", updated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebindScansTimelinePlayableAssets()
    {
        var projectDir = Path.Combine(_temp, "rebind-playable");
        var pluginsDir = Path.Combine(projectDir, "Assets", "Plugins");
        var scriptsDir = Path.Combine(projectDir, "Assets", "Scripts");
        var timelinesDir = Path.Combine(projectDir, "Assets", "Timelines");
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(scriptsDir);
        Directory.CreateDirectory(timelinesDir);

        const string dllGuid = "11111111111111111111111111111111";
        const string scriptGuid = "22222222222222222222222222222222";
        const int widgetFileId = 778011167; // Demo.Sub.Widget

        var dllMetaPath = Path.Combine(pluginsDir, "TimelineLib.dll.meta");
        await File.WriteAllTextAsync(dllMetaPath, $"fileFormatVersion: 2\nguid: {dllGuid}\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.cs"), "namespace Demo.Sub { public class Widget {} }\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.cs.meta"), $"fileFormatVersion: 2\nguid: {scriptGuid}\n", TestContext.Current.CancellationToken);

        var playablePath = Path.Combine(timelinesDir, "Cutscene.playable");
        await File.WriteAllTextAsync(playablePath, $$"""
            %YAML 1.1
            --- !u!114 &11400000
            MonoBehaviour:
              m_Script: {fileID: {{widgetFileId}}, guid: {{dllGuid}}, type: 3}
            """, TestContext.Current.CancellationToken);

        var apply = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath,
            "--fail-on-unresolved");
        Assert.Equal(0, apply.ExitCode);
        var updated = await File.ReadAllTextAsync(playablePath, TestContext.Current.CancellationToken);
        Assert.Contains($"{{fileID: 11500000, guid: {scriptGuid}, type: 3}}", updated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebindRemapsAndDeletesShadowedPackageShadersAndComputesKeepingCustomShaders()
    {
        var projectDir = Path.Combine(_temp, "rebind-shaders");
        var dummyShadersDir = Path.Combine(projectDir, "Assets", "Shader");
        var dummyComputesDir = Path.Combine(projectDir, "Assets", "ComputeShader");
        var materialsDir = Path.Combine(projectDir, "Assets", "Materials");
        var pkgShadersDir = Path.Combine(projectDir, "Library", "PackageCache", "com.unity.urp@10.10.1", "Shaders");
        Directory.CreateDirectory(dummyShadersDir);
        Directory.CreateDirectory(dummyComputesDir);
        Directory.CreateDirectory(materialsDir);
        Directory.CreateDirectory(pkgShadersDir);

        const string oldShaderGuid = "11111111111111111111111111111111";
        const string realShaderGuid = "22222222222222222222222222222222";
        const string customShaderGuid = "33333333333333333333333333333333";
        const string oldComputeGuid = "44444444444444444444444444444444";
        const string realComputeGuid = "55555555555555555555555555555555";

        var shadowedShader = Path.Combine(dummyShadersDir, "URP_Lit.shader");
        await File.WriteAllTextAsync(shadowedShader, "Shader \"Universal Render Pipeline/Lit\" { SubShader { Pass {} } }\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(shadowedShader + ".meta", $"fileFormatVersion: 2\nguid: {oldShaderGuid}\n", TestContext.Current.CancellationToken);

        var customShader = Path.Combine(dummyShadersDir, "Custom_Toon.shader");
        await File.WriteAllTextAsync(customShader, "Shader \"Custom/Toon\" { SubShader { Pass {} } }\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(customShader + ".meta", $"fileFormatVersion: 2\nguid: {customShaderGuid}\n", TestContext.Current.CancellationToken);

        var pkgShader = Path.Combine(pkgShadersDir, "Lit.shader");
        await File.WriteAllTextAsync(pkgShader, "Shader \"Universal Render Pipeline/Lit\" { SubShader { Pass {} } }\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(pkgShader + ".meta", $"fileFormatVersion: 2\nguid: {realShaderGuid}\n", TestContext.Current.CancellationToken);

        var shadowedCompute = Path.Combine(dummyComputesDir, "AutoExposure.asset");
        await File.WriteAllTextAsync(shadowedCompute, "%YAML 1.1\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(shadowedCompute + ".meta", $"fileFormatVersion: 2\nguid: {oldComputeGuid}\n", TestContext.Current.CancellationToken);

        var pkgCompute = Path.Combine(pkgShadersDir, "AutoExposure.compute");
        await File.WriteAllTextAsync(pkgCompute, "#pragma kernel KMain\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(pkgCompute + ".meta", $"fileFormatVersion: 2\nguid: {realComputeGuid}\n", TestContext.Current.CancellationToken);

        var matPath = Path.Combine(materialsDir, "Test.mat");
        await File.WriteAllTextAsync(matPath, $$"""
            %YAML 1.1
            --- !u!21 &2100000
            Material:
              m_Shader: {fileID: 4800000, guid: {{oldShaderGuid}}, type: 3}
              m_Compute: {fileID: 7200000, guid: {{oldComputeGuid}}, type: 3}
            """, TestContext.Current.CancellationToken);

        var dry = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dummy-shader-dir", dummyShadersDir,
            "--dummy-compute-dir", dummyComputesDir,
            "--dry-run");
        Assert.Equal(0, dry.ExitCode);
        Assert.True(File.Exists(shadowedShader));
        Assert.True(File.Exists(shadowedCompute));

        var apply = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dummy-shader-dir", dummyShadersDir,
            "--dummy-compute-dir", dummyComputesDir);
        Assert.Equal(0, apply.ExitCode);

        Assert.False(File.Exists(shadowedShader));
        Assert.False(File.Exists(shadowedShader + ".meta"));
        Assert.False(File.Exists(shadowedCompute));
        Assert.False(File.Exists(shadowedCompute + ".meta"));
        Assert.True(File.Exists(customShader));
        Assert.True(File.Exists(customShader + ".meta"));

        var updatedMat = await File.ReadAllTextAsync(matPath, TestContext.Current.CancellationToken);
        Assert.Contains($"guid: {realShaderGuid}", updatedMat, StringComparison.Ordinal);
        Assert.Contains($"guid: {realComputeGuid}", updatedMat, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecodeAddressablesDoesNotPolluteLabelsWithSpriteSubAssets()
    {
        var projectDir = Path.Combine(_temp, "aa-subassets");
        var uiDir = Path.Combine(projectDir, "Assets", "UI");
        Directory.CreateDirectory(uiDir);
        var iconsPath = Path.Combine(uiDir, "Icons.png");
        await File.WriteAllBytesAsync(iconsPath, [1, 2, 3], TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(iconsPath + ".meta", "fileFormatVersion: 2\nguid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\n", TestContext.Current.CancellationToken);

        var catalogPath = Path.Combine(_temp, "catalog-subassets.json");
        var manifestPath = Path.Combine(_temp, "manifest-subassets.json");

        var buckets = new (string Key, int[] Entries)[]
        {
            ("bundle_0", [0]),
            ("Assets/UI/Icons.png[icon_0]", [1]),
            ("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa[icon_0]", [1]),
            ("Assets/UI/Icons.png", [2]),
            ("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", [2]),
            ("Assets/UI/Icons.png[icon_1]", [3]),
            ("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa[icon_1]", [3]),
            ("UI", [1, 2, 3]),
        };

        using var keyMs = new MemoryStream();
        WriteI32(keyMs, buckets.Length);
        var keyOffsets = new int[buckets.Length];
        for (var i = 0; i < buckets.Length; i++)
        {
            keyOffsets[i] = (int)keyMs.Position;
            keyMs.WriteByte(0);
            var bytes = Encoding.ASCII.GetBytes(buckets[i].Key);
            WriteI32(keyMs, bytes.Length);
            keyMs.Write(bytes);
        }

        using var bucketMs = new MemoryStream();
        WriteI32(bucketMs, buckets.Length);
        for (var i = 0; i < buckets.Length; i++)
        {
            WriteI32(bucketMs, keyOffsets[i]);
            WriteI32(bucketMs, buckets[i].Entries.Length);
            foreach (var entryIdx in buckets[i].Entries)
                WriteI32(bucketMs, entryIdx);
        }

        using var entryMs = new MemoryStream();
        WriteI32(entryMs, 4);
        foreach (var (iid, prov, dep, pk) in new[] { (0, 0, -1, 0), (1, 1, 0, 1), (2, 1, 0, 3), (3, 1, 0, 5) })
        {
            foreach (var v in new[] { iid, prov, dep, 0, -1, pk, 0 })
                WriteI32(entryMs, v);
        }

        await File.WriteAllTextAsync(catalogPath, JsonSerializer.Serialize(new
        {
            m_ProviderIds = new[]
            {
                "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider",
                "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider",
            },
            m_InternalIds = new[]
            {
                "{RuntimePath}\\StandaloneWindows64\\ui_assets_all_1111.bundle",
                "Assets/UI/Icons.png[icon_0]",
                "Assets/UI/Icons.png",
                "Assets/UI/Icons.png[icon_1]",
            },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_KeyDataString = Convert.ToBase64String(keyMs.ToArray()),
            m_BucketDataString = Convert.ToBase64String(bucketMs.ToArray()),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = "",
        }), TestContext.Current.CancellationToken);

        var res = await RunUnityCliAsync(
            "decode-addressables",
            "--catalog", catalogPath,
            "--project", projectDir,
            "--out-manifest", manifestPath);
        Assert.Equal(0, res.ExitCode);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, TestContext.Current.CancellationToken));
        var entry = Assert.Single(doc.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("Assets/UI/Icons.png", entry.GetProperty("address").GetString());
        Assert.Equal(["UI"], entry.GetProperty("labels").EnumerateArray().Select(e => e.GetString()).ToList());
    }

    private static void WriteI32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static Task<BufferedCommandResult> RunUnityCliAsync(params string[] unityArgs)
    {
        var args = new List<string> { typeof(Program).Assembly.Location, "unity" };
        args.AddRange(unityArgs);
        return Cli.Wrap("dotnet")
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken)
            .Task;
    }
}
