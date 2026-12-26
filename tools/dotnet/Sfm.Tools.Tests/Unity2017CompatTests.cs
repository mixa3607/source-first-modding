using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using K4os.Compression.LZ4;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Shaders;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class Unity2017CompatTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-unity2017-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Fact]
    public void CompileLogParser_CapturesAsmdefReferenceErrors()
    {
        var logPath = Path.Combine(_temp, "batch-compile.log");
        File.WriteAllText(
            logPath,
            """
            Initializing Unity.PackageManager (PackageManager) v2017.4.13 for Unity v2017.4.13f1
            Assembly has reference to non-existent assembly 'Unity.Addressables' (Assets/Editor/Sfm/Addressables/Sfm.Editor.Addressables.asmdef)
            Scripts have compiler errors.
            """);

        var result = new UnityCompileLogParser().Parse(logPath);

        Assert.Equal(1, result.TotalErrors);
        Assert.Single(result.ErrorsByCode);
        Assert.Equal("ASMDEF", result.ErrorsByCode[0].Code);
        Assert.Equal(1, result.ErrorsByCode[0].Count);
    }

    [Fact]
    public void TemplateExcludes_StripsOptionalAsmdefFoldersOnUnityPre2019()
    {
        var emptyPackages = ReadOnlyDictionary<string, string>.Empty;
        var legacyExcludes = UnityProjectFixesService.GetTemplateExcludes("2017.4.13f1", emptyPackages);

        Assert.Contains("Assets/Editor/Sfm/TMP", legacyExcludes);
        Assert.Contains("Assets/Editor/Sfm/Addressables", legacyExcludes);
        Assert.Empty(UnityProjectFixesService.GetTemplateExcludes("2022.3.26f1", emptyPackages));

        Assert.False(UnityProjectFixesService.IsUnityVersionAtLeast("2017.4.13f1", 2018, 3));
        Assert.False(UnityProjectFixesService.IsUnityVersionAtLeast("2018.2.0f1", 2018, 3));
        Assert.True(UnityProjectFixesService.IsUnityVersionAtLeast("2018.3.0f1", 2018, 3));
        Assert.True(UnityProjectFixesService.IsUnityVersionAtLeast("6000.3.30f1", 2019, 1));

        var exported = Path.Combine(_temp, "exported");
        Directory.CreateDirectory(Path.Combine(exported, "Packages"));
        File.WriteAllText(
            Path.Combine(exported, "Packages", "manifest.json"),
            """{"dependencies":{"com.unity.textmeshpro":"1.2.4"}}""");
        var legacyTmpExcludes = UnityProjectFixesService.GetTemplateExcludes("2018.4.0f1", emptyPackages, exported);
        Assert.Contains("Assets/Editor/Sfm/TMP", legacyTmpExcludes);
        Assert.Contains("Assets/Editor/Sfm/Addressables", legacyTmpExcludes);

        var modernTmpPackages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["com.unity.textmeshpro"] = "1.4.0",
        };
        var inheritedExcludes = UnityProjectFixesService.GetTemplateExcludes("2018.4.0f1", modernTmpPackages, exported);
        Assert.DoesNotContain("Assets/Editor/Sfm/TMP", inheritedExcludes);
        Assert.Contains("Assets/Editor/Sfm/Addressables", inheritedExcludes);

        var tmpDir = Path.Combine(_temp, "Assets", "Editor", "Sfm", "TMP");
        Directory.CreateDirectory(tmpDir);
        File.WriteAllText(Path.Combine(tmpDir, "Sfm.Editor.TMP.asmdef"), "{}");
        File.WriteAllText(tmpDir + ".meta", "fileFormatVersion: 2\n");

        UnityProjectFixesService.RemoveExcludedTemplateEntries(_temp, legacyExcludes);
        Assert.False(Directory.Exists(tmpDir));
        Assert.False(File.Exists(tmpDir + ".meta"));

        Assert.Throws<InvalidDataException>(() => UnityProjectFixesService.RemoveExcludedTemplateEntries(_temp, ["."]));
        Assert.Throws<InvalidDataException>(() => UnityProjectFixesService.RemoveExcludedTemplateEntries(_temp, ["../escape"]));
        Assert.Throws<InvalidDataException>(() => UnityProjectFixesService.RemoveExcludedTemplateEntries(_temp, [""]));
    }

    [Fact]
    public void BootstrapConfigLoader_ParsesCreateAsmdefFlagWithTrueDefault()
    {
        File.WriteAllText(
            Path.Combine(_temp, "game.yaml"),
            """
            game:
              name: TestGame
              version: "1.0"
              exeName: TestGame
              dataDir: TestGame_Data
              unityVersion: "2017.4.13f1"
              langVersion: "6.0"
              scriptingBackend: mono
            datasets:
              exportedProjectDir: extracted/unity-assets/output/unity-project/ExportedProject
              polishedRoot: extracted/polished-cs/output
            unityProject:
              localDir: /tmp/unity-test
            """);
        Directory.CreateDirectory(Path.Combine(_temp, "config"));
        File.WriteAllText(
            Path.Combine(_temp, "config", "unity-project-bootstrap.yaml"),
            """
            unityProjectBootstrap:
              localAssemblies:
                - name: Assembly-CSharp-firstpass
                  destDir: Assets/Plugins/Assembly-CSharp-firstpass
                  createAsmdef: false
                - name: HumanAPI
                  destDir: Assets/Scripts/HumanAPI
            """);

        var loader = new UnityBootstrapConfigLoader(new RepoConfigService(new RepoManager()));
        var cfg = loader.Load(_temp, [], phaseOverride: null, dryRunOverride: null, targetDirOverride: null);

        Assert.Equal(2, cfg.LocalAssemblies.Count);
        Assert.False(cfg.LocalAssemblies[0].CreateAsmdef);
        Assert.True(cfg.LocalAssemblies[1].CreateAsmdef);
    }

    private static byte[] BuildSyntheticSubProgramChunk(uint version, string[] globalKeywords, string[]? localKeywords = null)
    {
        var dxbc = new byte[32];
        Encoding.ASCII.GetBytes("DXBC").CopyTo(dxbc, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24, 4), 32);

        using var chunkMs = new MemoryStream();
        using (var bw = new BinaryWriter(chunkMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(version);
            bw.Write(15u); // programType
            bw.Write(1u); // statsAlu
            bw.Write(0u); // statsTex
            bw.Write(0u); // statsFlow
            bw.Write(2u); // tier
            WriteAlignedStrings(bw, globalKeywords);
            if (localKeywords is not null)
                WriteAlignedStrings(bw, localKeywords);
            bw.Write((uint)dxbc.Length);
            bw.Write(dxbc);
            bw.Write(0u); // srcMap
            bw.Write(0u); // chCount
            bw.Write(0u); // cbCount
            bw.Write(0u); // bindCount
        }

        return chunkMs.ToArray();
    }

    private static void WriteAlignedStrings(BinaryWriter bw, string[] items)
    {
        bw.Write((uint)items.Length);
        foreach (var item in items)
        {
            var bytes = Encoding.UTF8.GetBytes(item);
            bw.Write((uint)bytes.Length);
            bw.Write(bytes);
            var pad = ((bytes.Length + 3) & ~3) - bytes.Length;
            for (var i = 0; i < pad; i++)
                bw.Write((byte)0);
        }
    }

    [Fact]
    public void ShaderBlobParser_DecodesUnity2017EightByteTableAndUnity2019LocalKeywordsBoundary()
    {
        // Unity 2017.4 (< 201806140) has a single keyword list; Unity 2019.1-2021.1 (== 201806140) has global + local lists.
        var chunk0 = BuildSyntheticSubProgramChunk(201708220u, ["FOG_EXP2"]);
        var chunk1 = BuildSyntheticSubProgramChunk(201806140u, ["FOG_LINEAR"], ["_EMISSION"]);

        // Table with 2 entries where entry[0] is placed AFTER entry[1] (non-sequential offsets).
        var tableSize = 4 + 2 * 8;
        var decomp = new byte[tableSize + chunk1.Length + chunk0.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(decomp.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(decomp.AsSpan(4, 4), (uint)(tableSize + chunk1.Length)); // entry[0] second
        BinaryPrimitives.WriteUInt32LittleEndian(decomp.AsSpan(8, 4), (uint)chunk0.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(decomp.AsSpan(12, 4), (uint)tableSize); // entry[1] first
        BinaryPrimitives.WriteUInt32LittleEndian(decomp.AsSpan(16, 4), (uint)chunk1.Length);
        chunk1.CopyTo(decomp, tableSize);
        chunk0.CopyTo(decomp, tableSize + chunk1.Length);

        var comp = new byte[LZ4Codec.MaximumOutputSize(decomp.Length)];
        var compLen = LZ4Codec.Encode(decomp, 0, decomp.Length, comp, 0, comp.Length);
        var json = JsonSerializer.Serialize(new
        {
            m_Platforms = new[] { 4 },
            m_Offsets = new[] { 0 },
            m_CompressedLengths = new[] { compLen },
            m_DecompressedLengths = new[] { decomp.Length },
            m_CompressedBlob = Convert.ToBase64String(comp, 0, compLen),
        });

        using var doc = JsonDocument.Parse(json);
        var platformBlob = UnityShaderBlobParser.DecompressPlatformBlob(doc.RootElement);
        Assert.True(platformBlob.IsLegacy8ByteTable);

        var entry0 = UnityShaderBlobParser.ParseSubProgramEntry(UnityShaderBlobParser.ReadBlobEntry(platformBlob, 0));
        Assert.Equal(["FOG_EXP2"], entry0.GlobalKeywords);
        Assert.Empty(entry0.LocalKeywords);
        Assert.Equal(32, entry0.Dxbc.Length);
        Assert.Null(entry0.Params.ParseError);

        // Exercises blobIndex > 0 stride arithmetic (8-byte table) and the 201806140 local-keywords boundary.
        var entry1 = UnityShaderBlobParser.ParseSubProgramEntry(UnityShaderBlobParser.ReadBlobEntry(platformBlob, 1));
        Assert.Equal(["FOG_LINEAR"], entry1.GlobalKeywords);
        Assert.Equal(["_EMISSION"], entry1.LocalKeywords);
        Assert.Equal(32, entry1.Dxbc.Length);
        Assert.Null(entry1.Params.ParseError);

        Assert.Throws<InvalidDataException>(() => UnityShaderBlobParser.ReadBlobEntry(platformBlob, 2));
    }

    [Fact]
    public void ComputeAssetParser_ParsesUnity2017FlatKernelsAndPackedTextureBindPoints()
    {
        const string yaml = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!72 &7200000
            ComputeShader:
              m_Name: LegacyCompute
              variants:
              - targetRenderer: 2
                kernels:
                - name: KMain
                  cbs:
                  - name: Params
                    bindPoint: 0
                  textures:
                  - name: _ZeroPair
                    bindPoint: 0
                  - name: _PairedOne
                    bindPoint: 65537
                  - name: _NoSampler
                    bindPoint: -65535
                  - name: _Unbound
                    bindPoint: -1
                  outBuffers:
                  - name: _DstTex
                    bindPoint: 0
                  code: 44584243000000000000000000000000
                  threadGroupSize: 040000000800000001000000
                constantBuffers:
                - name: Params
                  byteSize: 16
                  params:
                  - name: _Weight
                    type: 0
                    offset: 0
                    arraySize: 0
                    rowCount: 1
                    colCount: 1
            """;

        var rawBody = yaml[yaml.IndexOf("ComputeShader:", StringComparison.Ordinal)..];
        var summary = UnityComputeAssetParser.TrySummarizeBody(rawBody, "Fallback");
        Assert.NotNull(summary);
        Assert.Equal(["KMain"], summary.KernelNames);
        Assert.Equal(1, summary.VariantCount);

        var parsed = UnityComputeAssetParser.ParseYaml(yaml);

        Assert.Equal("LegacyCompute", parsed.Name);
        Assert.Single(parsed.Kernels);
        Assert.Equal(1, parsed.VariantCount);
        Assert.Single(parsed.DxbcVariants);
        Assert.Equal([4u, 8u, 1u], parsed.DxbcVariants[0].ThreadGroupSize);
        Assert.Collection(
            parsed.DxbcVariants[0].Params.Textures,
            t =>
            {
                Assert.Equal("_ZeroPair", t.Name);
                Assert.Equal(0, t.BindPoint);
                Assert.Equal(0, t.SamplerBindPoint);
            },
            t =>
            {
                Assert.Equal("_PairedOne", t.Name);
                Assert.Equal(1, t.BindPoint);
                Assert.Equal(1, t.SamplerBindPoint);
            },
            t =>
            {
                Assert.Equal("_NoSampler", t.Name);
                Assert.Equal(1, t.BindPoint);
                Assert.Equal(-1, t.SamplerBindPoint);
            },
            t =>
            {
                Assert.Equal("_Unbound", t.Name);
                Assert.Equal(-1, t.BindPoint);
                Assert.Equal(-1, t.SamplerBindPoint);
            });
    }
}
