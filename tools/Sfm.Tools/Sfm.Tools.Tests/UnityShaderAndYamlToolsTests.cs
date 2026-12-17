using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityShaderAndYamlToolsTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-unity-ext-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public async Task RebindDedupDummyShadersRemapsDeletesAndIsIdempotent()
    {
        var projectDir = Path.Combine(_temp, "dedup-project");
        var shadersDir = Path.Combine(projectDir, "Assets", "Shader");
        var materialsDir = Path.Combine(projectDir, "Assets", "Materials");
        Directory.CreateDirectory(shadersDir);
        Directory.CreateDirectory(materialsDir);

        const string canonicalGuid = "11111111111111111111111111111111";
        const string dup0Guid = "22222222222222222222222222222222";
        const string dup1Guid = "33333333333333333333333333333333";
        const string dummyBody = "Shader \"Custom/Toon\" {\n\tSubShader {\n\t\tPass { Name \"DummyShader\" }\n\t}\n}\n";

        var canonicalPath = Path.Combine(shadersDir, "Custom_Toon.shader");
        var dup0Path = Path.Combine(shadersDir, "Custom_Toon_0.shader");
        var dup1Path = Path.Combine(shadersDir, "Custom_Toon_1.shader");
        await File.WriteAllTextAsync(canonicalPath, dummyBody, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(canonicalPath + ".meta", $"fileFormatVersion: 2\nguid: {canonicalGuid}\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(dup0Path, dummyBody, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(dup0Path + ".meta", $"fileFormatVersion: 2\nguid: {dup0Guid}\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(dup1Path, dummyBody, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(dup1Path + ".meta", $"fileFormatVersion: 2\nguid: {dup1Guid}\n",
            TestContext.Current.CancellationToken);

        var matPath = Path.Combine(materialsDir, "Hero.mat");
        var originalMat = $$"""
            %YAML 1.1
            --- !u!21 &2100000
            Material:
              m_Shader: {fileID: 4800000, guid: {{dup0Guid}}, type: 3}
              m_ExtraRef: {fileID: 4800000, guid: {{dup1Guid}}, type: 3}
            """;
        await File.WriteAllTextAsync(matPath, originalMat, TestContext.Current.CancellationToken);

        // 1. Dry-run reports 2 duplicates without modifying or deleting files.
        var dry = await RunUnityCliAsync(_temp, "rebind", "--project", projectDir, "--dedup-dummy-shaders", "--dry-run");
        Assert.Equal(0, dry.ExitCode);
        using (var doc = JsonDocument.Parse(dry.StandardOutput))
        {
            Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("dummyShadersDeduplicated").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("shadersRemapped").GetInt32());
        }

        Assert.True(File.Exists(dup0Path));
        Assert.True(File.Exists(dup1Path));
        Assert.Equal(originalMat, await File.ReadAllTextAsync(matPath, TestContext.Current.CancellationToken));

        // 2. Apply remaps references to canonical GUID and deletes duplicates + .meta.
        var apply = await RunUnityCliAsync(_temp, "rebind", "--project", projectDir, "--dedup-dummy-shaders");
        Assert.Equal(0, apply.ExitCode);
        Assert.True(File.Exists(canonicalPath));
        Assert.False(File.Exists(dup0Path));
        Assert.False(File.Exists(dup0Path + ".meta"));
        Assert.False(File.Exists(dup1Path));
        Assert.False(File.Exists(dup1Path + ".meta"));

        var updatedMat = await File.ReadAllTextAsync(matPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(dup0Guid, updatedMat, StringComparison.Ordinal);
        Assert.DoesNotContain(dup1Guid, updatedMat, StringComparison.Ordinal);
        Assert.Contains($"{{fileID: 4800000, guid: {canonicalGuid}, type: 3}}", updatedMat, StringComparison.Ordinal);

        // 3. Second run must be idempotent.
        var second = await RunUnityCliAsync(_temp, "rebind", "--project", projectDir, "--dedup-dummy-shaders");
        Assert.Equal(0, second.ExitCode);
        using (var doc = JsonDocument.Parse(second.StandardOutput))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("dummyShadersDeduplicated").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("filesModified").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("shadersRemapped").GetInt32());
        }
    }

    [Fact]
    public async Task FixSerializeRefsConvertsRidsRemovesEmptyAndIsIdempotent()
    {
        var projectDir = Path.Combine(_temp, "serref-project");
        var tablesDir = Path.Combine(projectDir, "Assets", "LocalizationFiles");
        Directory.CreateDirectory(tablesDir);

        var populatedPath = Path.Combine(tablesDir, "SharedData.asset");
        var populatedOriginal = """
            %YAML 1.1
            --- !u!114 &11400000
            MonoBehaviour:
              m_Name: SharedData
              references:
                  version: 1
                  RefIds:
                  - rid: 0
                    type: {class: Comment, ns: UnityEngine.Localization.Metadata, asm: Unity.Localization}
                    data:
                      m_CommentText: Zero
                  - rid: 10
                    type: {class: Comment, ns: UnityEngine.Localization.Metadata, asm: Unity.Localization}
                    data:
                      m_CommentText: Ten
                  - rid: 198
                    type: {class: Comment, ns: UnityEngine.Localization.Metadata, asm: Unity.Localization}
                    data:
                      m_CommentText: OneNinetyEight
              m_After: 42
            """;
        await File.WriteAllTextAsync(populatedPath, populatedOriginal, TestContext.Current.CancellationToken);

        var emptyPath = Path.Combine(tablesDir, "Table_en.asset");
        await File.WriteAllTextAsync(emptyPath, """
            %YAML 1.1
            --- !u!114 &11400000
            MonoBehaviour:
              m_Name: Table_en
              references:
                  version: 1
                  RefIds: []
            """, TestContext.Current.CancellationToken);

        // 1. Dry-run reports 2 modified files without mutating disk.
        var dry = await RunUnityCliAsync(_temp, "fix-serialize-refs", "--project", projectDir, "--dry-run");
        Assert.Equal(0, dry.ExitCode);
        using (var doc = JsonDocument.Parse(dry.StandardOutput))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("filesModified").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("blocksConverted").GetInt32());
            Assert.Equal(3, doc.RootElement.GetProperty("entriesConverted").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("emptyRefIdsRemoved").GetInt32());
        }

        Assert.Equal(populatedOriginal, await File.ReadAllTextAsync(populatedPath, TestContext.Current.CancellationToken));

        // 2. Apply converts rid 0 -> 00000000:, rid 10 -> 0000000a:, rid 198 -> 000000c6:, removes RefIds: [].
        var apply = await RunUnityCliAsync(_temp, "fix-serialize-refs", "--project", projectDir);
        Assert.Equal(0, apply.ExitCode);

        var fixedPopulated = await File.ReadAllTextAsync(populatedPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("RefIds:", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("    00000000:", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("    0000000a:", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("    000000c6:", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("m_CommentText: Zero", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("m_CommentText: Ten", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("m_CommentText: OneNinetyEight", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("  m_After: 42", fixedPopulated, StringComparison.Ordinal);

        var fixedEmpty = await File.ReadAllTextAsync(emptyPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("RefIds:", fixedEmpty, StringComparison.Ordinal);
        Assert.Contains("version: 1", fixedEmpty, StringComparison.Ordinal);

        // 3. Second run must be 100% idempotent.
        var second = await RunUnityCliAsync(_temp, "fix-serialize-refs", "--project", projectDir);
        Assert.Equal(0, second.ExitCode);
        using (var doc = JsonDocument.Parse(second.StandardOutput))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("filesModified").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("entriesConverted").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("emptyRefIdsRemoved").GetInt32());
        }
    }

    [Fact]
    public async Task ExtractShadersParsesBinaryParamsAndDetectsCoOccurringKeywords()
    {
        var primaryRoot = Path.Combine(_temp, "primary");
        var outDir = Path.Combine(_temp, "shaders-out");
        var dbPath = Path.Combine(_temp, "unity-assets.sqlite");
        Directory.CreateDirectory(primaryRoot);

        // Build two valid ShaderSubProgram binary chunks (VS + PS) and wrap in a Unity LZ4 blob.
        var vsChunk = BuildSyntheticSubProgramChunk(
            programType: 18,
            globalKeywords: ["_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE"],
            localKeywords: [],
            cbName: "UnityPerMaterial",
            fieldName: "_WindSpeed",
            matrixName: "unity_ObjectToWorld",
            textureName: null);
        var psChunk = BuildSyntheticSubProgramChunk(
            programType: 18,
            globalKeywords: ["FOG_EXP2"],
            localKeywords: [],
            cbName: "UnityPerMaterial",
            fieldName: "_BaseColor",
            matrixName: null,
            textureName: "_MainTex");

        var blob = BuildUnityBlob([vsChunk, psChunk]);
        var compressed = new byte[LZ4Codec.MaximumOutputSize(blob.Length)];
        var compLen = LZ4Codec.Encode(blob, 0, blob.Length, compressed, 0, compressed.Length);
        var base64Blob = Convert.ToBase64String(compressed, 0, compLen);

        var shaderJsonObj = new
        {
            m_CompressedBlob = base64Blob,
            m_Offsets = new[] { new[] { 0 } },
            m_CompressedLengths = new[] { new[] { compLen } },
            m_DecompressedLengths = new[] { new[] { blob.Length } },
            m_DefaultTextures = new Dictionary<string, object> { ["_NoiseTex"] = new { m_PathID = 42 } },
            m_NonModifiableTextures = new Dictionary<string, object>(),
            m_ParsedForm = new
            {
                m_PropInfo = new
                {
                    m_Props = new[]
                    {
                        new
                        {
                            m_Name = "_BaseColor",
                            m_Description = "Base Color",
                            m_Type = 0,
                            m_Flags = 0u,
                            m_DefValue_0_ = 1.0,
                            m_DefValue_1_ = 1.0,
                            m_DefValue_2_ = 1.0,
                            m_DefValue_3_ = 1.0,
                            m_DefTexture = new { m_Name = "", m_TexDim = 0 },
                        },
                    },
                },
                m_SubShaders = new[]
                {
                    new
                    {
                        m_Passes = new[]
                        {
                            new
                            {
                                m_Type = 0,
                                m_State = new { m_Name = "Universal Forward" },
                                m_NameIndices = new Dictionary<string, int>
                                {
                                    ["_MAIN_LIGHT_SHADOWS"] = 0,
                                    ["_MAIN_LIGHT_SHADOWS_CASCADE"] = 1,
                                    ["FOG_EXP2"] = 2,
                                    ["FOG_LINEAR"] = 3,
                                },
                                m_ProgVertex = new
                                {
                                    m_SubPrograms = new[]
                                    {
                                        new
                                        {
                                            m_BlobIndex = 0,
                                            m_GlobalKeywordIndices = new[] { 0, 1 },
                                            m_LocalKeywordIndices = Array.Empty<int>(),
                                        },
                                    },
                                },
                                m_ProgFragment = new
                                {
                                    m_SubPrograms = new[]
                                    {
                                        new
                                        {
                                            m_BlobIndex = 1,
                                            m_GlobalKeywordIndices = new[] { 2 },
                                            m_LocalKeywordIndices = Array.Empty<int>(),
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            },
        };

        const string relJsonPath = "shaders/Custom_Test.json";
        var fullJsonPath = Path.Combine(primaryRoot, relJsonPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullJsonPath)!);
        await File.WriteAllTextAsync(fullJsonPath, JsonSerializer.Serialize(shaderJsonObj),
            TestContext.Current.CancellationToken);

        await using (var con = new SqliteConnection($"Data Source={dbPath}"))
        {
            await con.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = con.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE shaders (
                    name TEXT NOT NULL,
                    json_path TEXT NOT NULL,
                    fallback_name TEXT NOT NULL
                );
                INSERT INTO shaders (name, json_path, fallback_name)
                VALUES ('Custom/Test', 'shaders/Custom_Test.json', 'Hidden/Fallback');
                """;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        // Run from _temp (outside repo root) so optional decompiler is absent and gracefully skipped.
        var res = await RunUnityCliAsync(
            _temp,
            "extract-shaders",
            "--unity-db", dbPath,
            "--primary-root", primaryRoot,
            "--out-dir", outDir,
            "--name-prefix", "Custom/");
        Assert.Equal(0, res.ExitCode);

        using var summaryDoc = JsonDocument.Parse(res.StandardOutput);
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("shadersExtracted").GetInt32());
        Assert.Equal(2, summaryDoc.RootElement.GetProperty("dxbcExtracted").GetInt32());
        Assert.Equal(0, summaryDoc.RootElement.GetProperty("parseErrors").GetInt32());
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("vsWithConstantBuffers").GetInt32());

        var metaPath = Path.Combine(outDir, "Custom__Test", "meta.json");
        Assert.True(File.Exists(metaPath));
        using var metaDoc = JsonDocument.Parse(await File.ReadAllTextAsync(metaPath, TestContext.Current.CancellationToken));

        Assert.True(metaDoc.RootElement.GetProperty("defaultTextures").TryGetProperty("_NoiseTex", out _));
        var pass0 = metaDoc.RootElement.GetProperty("passes")[0];
        var coOccurring = pass0.GetProperty("coOccurringKeywords")
            .EnumerateArray()
            .Select(arr => (arr[0].GetString()!, arr[1].GetString()!))
            .ToList();

        Assert.Contains(("_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE"), coOccurring);
        Assert.DoesNotContain(("FOG_EXP2", "FOG_LINEAR"), coOccurring);

        var variants = pass0.GetProperty("variants");
        Assert.Equal(2, variants.GetArrayLength());
        var vsParams = variants[0].GetProperty("params");
        Assert.Equal("UnityPerMaterial", vsParams.GetProperty("constantBuffers")[0].GetProperty("name").GetString());
        Assert.Equal("_WindSpeed", vsParams.GetProperty("constantBuffers")[0].GetProperty("fields")[0].GetProperty("name").GetString());
        Assert.Equal("unity_ObjectToWorld", vsParams.GetProperty("constantBuffers")[0].GetProperty("matrices")[0].GetProperty("name").GetString());

        var psParams = variants[1].GetProperty("params");
        Assert.Equal("_MainTex", psParams.GetProperty("textures")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ExtractShadersSupportsUnity2022PlayerSubProgramsAndCommonParameters()
    {
        var primaryRoot = Path.Combine(_temp, "primary-2022");
        var outDir = Path.Combine(_temp, "out-2022");
        var dbPath = Path.Combine(_temp, "unity-2022.sqlite");
        Directory.CreateDirectory(primaryRoot);

        static byte[] MakeDxbc(int totalSize)
        {
            var dxbc = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC").CopyTo(dxbc, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24, 4), (uint)totalSize);
            return dxbc;
        }

        // Entry 0 (seg 1): VS ParamBlob (version 202012090) with CB "$Globals" + field "_Color" and CB binding.
        byte[] vsParamBlob;
        using (var ms = new MemoryStream())
        {
            WriteU32(ms, 202012090);
            WriteU32(ms, 1); // cbCount
            WriteAlignedString(ms, "$Globals");
            WriteI32(ms, 32);
            WriteU32(ms, 1); // fieldCount
            WriteAlignedString(ms, "_Color");
            WriteI32(ms, 0);
            WriteI32(ms, 1);
            WriteI32(ms, 4);
            WriteI32(ms, 0);
            WriteI32(ms, 0);
            WriteI32(ms, 0);
            WriteU32(ms, 0); // structCount
            WriteU32(ms, 1); // bindCount
            WriteAlignedString(ms, "$Globals");
            WriteI32(ms, 1); // CB binding
            WriteI32(ms, 0);
            WriteI32(ms, 0);
            vsParamBlob = ms.ToArray();
        }

        // Entry 1 (seg 1): VS SubProg (version 202012090) with unified keyword list + DXBC + channels tail.
        byte[] vsSubProg;
        using (var ms = new MemoryStream())
        {
            WriteU32(ms, 202012090);
            WriteU32(ms, 15); // D3D11 Vertex
            WriteU32(ms, 4);
            WriteU32(ms, 0);
            WriteU32(ms, 0);
            WriteU32(ms, 2);
            WriteU32(ms, 0); // unified kwCount
            var dxbc = MakeDxbc(48);
            var code = new byte[12 + dxbc.Length];
            dxbc.CopyTo(code, 12);
            WriteU32(ms, (uint)code.Length);
            ms.Write(code);
            WriteU32(ms, 1); // srcMap
            WriteU32(ms, 1); // chCount
            WriteI32(ms, 0);
            WriteI32(ms, 0);
            vsSubProg = ms.ToArray();
        }

        // Entry 2 (seg 1): empty PS ParamBlob (shared texture comes from m_CommonParameters).
        byte[] psParamBlob;
        using (var ms = new MemoryStream())
        {
            WriteU32(ms, 202012090);
            WriteU32(ms, 0); // cbCount
            WriteU32(ms, 0); // bindCount
            psParamBlob = ms.ToArray();
        }

        // Entry 3 (seg 1): PS SubProg (version 202012090).
        byte[] psSubProg;
        using (var ms = new MemoryStream())
        {
            WriteU32(ms, 202012090);
            WriteU32(ms, 17); // D3D11 Fragment
            WriteU32(ms, 4);
            WriteU32(ms, 1);
            WriteU32(ms, 0);
            WriteU32(ms, 1);
            WriteU32(ms, 0);
            var dxbc = MakeDxbc(40);
            var code = new byte[8 + dxbc.Length];
            dxbc.CopyTo(code, 8);
            WriteU32(ms, (uint)code.Length);
            ms.Write(code);
            WriteU32(ms, 0);
            WriteU32(ms, 0);
            psSubProg = ms.ToArray();
        }

        // Segment 0: entry table (4 entries pointing into segment 1). Segment 1: payloads.
        byte[] seg1;
        int off0, off1, off2, off3;
        using (var ms = new MemoryStream())
        {
            off0 = (int)ms.Position;
            ms.Write(vsParamBlob);
            off1 = (int)ms.Position;
            ms.Write(vsSubProg);
            off2 = (int)ms.Position;
            ms.Write(psParamBlob);
            off3 = (int)ms.Position;
            ms.Write(psSubProg);
            seg1 = ms.ToArray();
        }

        byte[] seg0;
        using (var ms = new MemoryStream())
        {
            WriteU32(ms, 4);
            WriteU32(ms, (uint)off0); WriteU32(ms, (uint)vsParamBlob.Length); WriteU32(ms, 1);
            WriteU32(ms, (uint)off1); WriteU32(ms, (uint)vsSubProg.Length); WriteU32(ms, 1);
            WriteU32(ms, (uint)off2); WriteU32(ms, (uint)psParamBlob.Length); WriteU32(ms, 1);
            WriteU32(ms, (uint)off3); WriteU32(ms, (uint)psSubProg.Length); WriteU32(ms, 1);
            seg0 = ms.ToArray();
        }

        var comp0 = new byte[LZ4Codec.MaximumOutputSize(seg0.Length)];
        var comp0Len = LZ4Codec.Encode(seg0, 0, seg0.Length, comp0, 0, comp0.Length);
        var comp1 = new byte[LZ4Codec.MaximumOutputSize(seg1.Length)];
        var comp1Len = LZ4Codec.Encode(seg1, 0, seg1.Length, comp1, 0, comp1.Length);

        var combinedComp = new byte[comp0Len + comp1Len];
        Buffer.BlockCopy(comp0, 0, combinedComp, 0, comp0Len);
        Buffer.BlockCopy(comp1, 0, combinedComp, comp0Len, comp1Len);

        var shaderJsonObj = new
        {
            m_Platforms = new[] { 15, 4 }, // D3D11 is at platform index 1
            m_CompressedBlob = Convert.ToBase64String(combinedComp),
            m_Offsets = new[] { new[] { 0 }, new[] { 0, comp0Len } },
            m_CompressedLengths = new[] { new[] { 0 }, new[] { comp0Len, comp1Len } },
            m_DecompressedLengths = new[] { new[] { 0 }, new[] { seg0.Length, seg1.Length } },
            m_DefaultTextures = new Dictionary<string, object>(),
            m_NonModifiableTextures = new Dictionary<string, object>(),
            m_ParsedForm = new
            {
                m_KeywordNames = new[] { "STEREO_INSTANCING_ON", "INSTANCING_ON" },
                m_PropInfo = new { m_Props = Array.Empty<object>() },
                m_SubShaders = new[]
                {
                    new
                    {
                        m_Passes = new[]
                        {
                            new
                            {
                                m_Type = 0,
                                m_State = new { m_Name = "Main" },
                                m_NameIndices = new Dictionary<string, int>
                                {
                                    ["UnityPerDraw"] = 0,
                                    ["unity_ObjectToWorld"] = 1,
                                    ["_MainTex"] = 2,
                                },
                                m_ProgVertex = new
                                {
                                    m_SubPrograms = Array.Empty<object>(),
                                    m_PlayerSubPrograms = new object[]
                                    {
                                        Array.Empty<object>(),
                                        Array.Empty<object>(),
                                        Array.Empty<object>(),
                                        new object[]
                                        {
                                            new { m_BlobIndex = 99, m_GpuProgramType = 5, m_KeywordIndices = Array.Empty<int>() }, // non-D3D11 ignored
                                            new { m_BlobIndex = 1, m_GpuProgramType = 15, m_KeywordIndices = Array.Empty<int>() },
                                        },
                                    },
                                    m_ParameterBlobIndices = new[]
                                    {
                                        Array.Empty<int>(),
                                        Array.Empty<int>(),
                                        Array.Empty<int>(),
                                        new[] { 99, 0 },
                                    },
                                    m_CommonParameters = new
                                    {
                                        m_ConstantBuffers = new[]
                                        {
                                            new
                                            {
                                                m_NameIndex = 0,
                                                m_Size = 176,
                                                m_VectorParams = Array.Empty<object>(),
                                                m_MatrixParams = new[]
                                                {
                                                    new { m_NameIndex = 1, m_OffsetInConstantBuffer = 0, m_RowCount = 4, m_ArraySize = 0, m_Type = 0 },
                                                },
                                            },
                                        },
                                        m_ConstantBufferBindings = new[] { new { m_NameIndex = 0, m_Index = 1 } },
                                        m_TextureParams = Array.Empty<object>(),
                                        m_BufferParams = Array.Empty<object>(),
                                        m_UAVParams = Array.Empty<object>(),
                                    },
                                },
                                m_ProgFragment = new
                                {
                                    m_SubPrograms = Array.Empty<object>(),
                                    m_PlayerSubPrograms = new object[]
                                    {
                                        Array.Empty<object>(),
                                        Array.Empty<object>(),
                                        Array.Empty<object>(),
                                        new object[]
                                        {
                                            new { m_BlobIndex = 3, m_GpuProgramType = 17, m_KeywordIndices = Array.Empty<int>() },
                                        },
                                    },
                                    m_ParameterBlobIndices = new[]
                                    {
                                        Array.Empty<int>(),
                                        Array.Empty<int>(),
                                        Array.Empty<int>(),
                                        new[] { 2 },
                                    },
                                    m_CommonParameters = new
                                    {
                                        m_ConstantBuffers = Array.Empty<object>(),
                                        m_ConstantBufferBindings = Array.Empty<object>(),
                                        m_TextureParams = new[]
                                        {
                                            new { m_NameIndex = 2, m_Index = 0, m_SamplerIndex = 0, m_Dim = 2 },
                                        },
                                        m_BufferParams = Array.Empty<object>(),
                                        m_UAVParams = Array.Empty<object>(),
                                    },
                                },
                            },
                        },
                    },
                },
            },
        };

        const string relJsonPath = "shaders/Custom_Unity2022.json";
        var fullJsonPath = Path.Combine(primaryRoot, relJsonPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullJsonPath)!);
        await File.WriteAllTextAsync(fullJsonPath, JsonSerializer.Serialize(shaderJsonObj),
            TestContext.Current.CancellationToken);

        await using (var con = new SqliteConnection($"Data Source={dbPath}"))
        {
            await con.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = con.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE shaders (
                    name TEXT NOT NULL,
                    json_path TEXT NOT NULL,
                    fallback_name TEXT NOT NULL
                );
                INSERT INTO shaders (name, json_path, fallback_name)
                VALUES ('Custom/Unity2022', 'shaders/Custom_Unity2022.json', '');
                """;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var res = await RunUnityCliAsync(
            _temp,
            "extract-shaders",
            "--unity-db", dbPath,
            "--primary-root", primaryRoot,
            "--out-dir", outDir,
            "--name-prefix", "Custom/");
        Assert.Equal(0, res.ExitCode);

        using var summaryDoc = JsonDocument.Parse(res.StandardOutput);
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("shadersExtracted").GetInt32());
        Assert.Equal(2, summaryDoc.RootElement.GetProperty("dxbcExtracted").GetInt32());
        Assert.Equal(0, summaryDoc.RootElement.GetProperty("parseErrors").GetInt32());
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("vsWithConstantBuffers").GetInt32());

        var metaPath = Path.Combine(outDir, "Custom__Unity2022", "meta.json");
        using var metaDoc = JsonDocument.Parse(await File.ReadAllTextAsync(metaPath, TestContext.Current.CancellationToken));
        var pass0 = metaDoc.RootElement.GetProperty("passes")[0];
        Assert.Equal(1, pass0.GetProperty("vpCount").GetInt32());
        Assert.Equal(1, pass0.GetProperty("fpCount").GetInt32());

        var vsCbs = pass0.GetProperty("variants")[0].GetProperty("params").GetProperty("constantBuffers")
            .EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Contains("UnityPerDraw", vsCbs);
        Assert.Contains("$Globals", vsCbs);

        var psTex = pass0.GetProperty("variants")[1].GetProperty("params").GetProperty("textures")[0].GetProperty("name").GetString();
        Assert.Equal("_MainTex", psTex);
    }

    [Fact]
    public async Task DecodeAddressablesResolvesAudioFallbackManifestAndRemapsGuids()
    {
        var projectDir = Path.Combine(_temp, "aa-project");
        var audioDir = Path.Combine(projectDir, "Assets", "Audio", "Music");
        var locDir = Path.Combine(projectDir, "Assets", "MonoBehaviour");
        var prefabsDir = Path.Combine(projectDir, "Assets", "Prefabs");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(locDir);
        Directory.CreateDirectory(prefabsDir);

        const string oldAudioGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string newAudioGuid = "11111111111111111111111111111111";

        // Catalog references .wav, project on disk has .ogg fallback.
        var oggPath = Path.Combine(audioDir, "Theme.ogg");
        await File.WriteAllTextAsync(oggPath, "ogg", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(oggPath + ".meta", $"fileFormatVersion: 2\nguid: {newAudioGuid}\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(locDir, "LocalizationSettings.asset"), "%YAML 1.1\n",
            TestContext.Current.CancellationToken);

        var prefabPath = Path.Combine(prefabsDir, "Refs.prefab");
        await File.WriteAllTextAsync(prefabPath, $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_AssetGUID: {{oldAudioGuid}}
              _guid: {{oldAudioGuid}}
              m_TableCollectionName: GUID:{{oldAudioGuid}}
              m_TableCollectionNameGuidString: {{oldAudioGuid}}
            """, TestContext.Current.CancellationToken);

        var catalogPath = Path.Combine(_temp, "catalog.json");
        var manifestPath = Path.Combine(_temp, "manifest.json");
        await File.WriteAllTextAsync(catalogPath, BuildSyntheticCatalogJson(
            bundleInternalId: "{RuntimePath}\\StandaloneWindows64\\musictracks_assets_all_abcd.bundle",
            assetInternalId: "Assets/Audio/Music/Theme.wav",
            primaryKey: "Assets/Audio/Music/Theme.wav",
            oldGuid: oldAudioGuid,
            label: "Preload"), TestContext.Current.CancellationToken);

        var apply = await RunUnityCliAsync(
            _temp,
            "decode-addressables",
            "--catalog", catalogPath,
            "--project", projectDir,
            "--out-manifest", manifestPath,
            "--remap-guids");
        Assert.Equal(0, apply.ExitCode);

        using (var resDoc = JsonDocument.Parse(apply.StandardOutput))
        {
            Assert.Equal(1, resDoc.RootElement.GetProperty("matchedEntries").GetInt32());
            Assert.Equal(1, resDoc.RootElement.GetProperty("audioFallbackMatches").GetInt32());
            Assert.Equal(4, resDoc.RootElement.GetProperty("yamlGuidsRemapped").GetInt32());
        }

        using (var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, TestContext.Current.CancellationToken)))
        {
            Assert.Equal("Assets/MonoBehaviour/LocalizationSettings.asset",
                manifestDoc.RootElement.GetProperty("localizationSettingsPath").GetString());
            var entry = manifestDoc.RootElement.GetProperty("entries")[0];
            Assert.Equal("musictracks", entry.GetProperty("group").GetString());
            Assert.Equal("Assets/Audio/Music/Theme.ogg", entry.GetProperty("assetPath").GetString());
            Assert.Equal("Assets/Audio/Music/Theme.wav", entry.GetProperty("address").GetString());
            Assert.Equal("Preload", entry.GetProperty("labels")[0].GetString());
        }

        var remappedPrefab = await File.ReadAllTextAsync(prefabPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(oldAudioGuid, remappedPrefab, StringComparison.Ordinal);
        Assert.Contains($"m_AssetGUID: {newAudioGuid}", remappedPrefab, StringComparison.Ordinal);
        Assert.Contains($"_guid: {newAudioGuid}", remappedPrefab, StringComparison.Ordinal);
        Assert.Contains($"m_TableCollectionName: GUID:{newAudioGuid}", remappedPrefab, StringComparison.Ordinal);
        Assert.Contains($"m_TableCollectionNameGuidString: {newAudioGuid}", remappedPrefab, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecodeAddressablesInfersPackSeparatelyFromDistinctBundlesPerGroup()
    {
        var projectDir = Path.Combine(_temp, "aa-packmode");
        var prefabsDir = Path.Combine(projectDir, "Assets", "Prefabs");
        Directory.CreateDirectory(prefabsDir);

        foreach (var file in new[] { "A.prefab", "B.prefab", "C.prefab", "D.prefab" })
            await File.WriteAllTextAsync(Path.Combine(prefabsDir, file), "%YAML 1.1\n", TestContext.Current.CancellationToken);

        var catalogPath = Path.Combine(_temp, "catalog-packmode.json");
        var manifestPath = Path.Combine(_temp, "manifest-packmode.json");
        await File.WriteAllTextAsync(catalogPath, BuildMultiEntryCatalogJson(
        [
            ("{RuntimePath}\\StandaloneWindows64\\separate_assets_a_1111.bundle", "Assets/Prefabs/A.prefab"),
            ("{RuntimePath}\\StandaloneWindows64\\separate_assets_b_2222.bundle", "Assets/Prefabs/B.prefab"),
            ("{RuntimePath}\\StandaloneWindows64\\together_assets_all_3333.bundle", "Assets/Prefabs/C.prefab"),
            ("{RuntimePath}\\StandaloneWindows64\\together_assets_all_3333.bundle", "Assets/Prefabs/D.prefab"),
        ]), TestContext.Current.CancellationToken);

        var result = await RunUnityCliAsync(
            _temp,
            "decode-addressables",
            "--catalog", catalogPath,
            "--project", projectDir,
            "--out-manifest", manifestPath);
        Assert.Equal(0, result.ExitCode);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, TestContext.Current.CancellationToken));
        var groups = doc.RootElement.GetProperty("groups")
            .EnumerateArray()
            .ToDictionary(
                g => g.GetProperty("name").GetString()!,
                g => (
                    Mode: g.GetProperty("bundleMode").GetString()!,
                    Bundles: g.GetProperty("distinctBundleCount").GetInt32()),
                StringComparer.Ordinal);

        Assert.Equal(("PackSeparately", 2), groups["separate"]);
        Assert.Equal(("PackTogether", 1), groups["together"]);
    }

    private static string BuildMultiEntryCatalogJson((string BundleId, string AssetPath)[] items)
    {
        var internalIds = new List<string>();
        var bundleEntryIndex = new Dictionary<string, (int EntryIdx, int BucketIdx)>(StringComparer.Ordinal);
        var entries = new List<(int InternalId, int Provider, int DepKey, int PrimaryKey)>();
        var buckets = new List<(string Key, int EntryIdx)>();

        foreach (var (bundleId, _) in items)
        {
            if (bundleEntryIndex.ContainsKey(bundleId))
                continue;

            var idIdx = internalIds.Count;
            internalIds.Add(bundleId);
            var entryIdx = entries.Count;
            var bucketIdx = buckets.Count;
            buckets.Add(($"bundle_{bucketIdx}", entryIdx));
            entries.Add((idIdx, 0, -1, bucketIdx));
            bundleEntryIndex[bundleId] = (entryIdx, bucketIdx);
        }

        foreach (var (bundleId, assetPath) in items)
        {
            var idIdx = internalIds.Count;
            internalIds.Add(assetPath);
            var entryIdx = entries.Count;
            var primaryBucketIdx = buckets.Count;
            buckets.Add((assetPath, entryIdx));
            entries.Add((idIdx, 1, bundleEntryIndex[bundleId].BucketIdx, primaryBucketIdx));
        }

        using var keyMs = new MemoryStream();
        WriteI32(keyMs, buckets.Count);
        var keyOffsets = new int[buckets.Count];
        for (var i = 0; i < buckets.Count; i++)
        {
            keyOffsets[i] = (int)keyMs.Position;
            WriteAsciiKey(keyMs, buckets[i].Key);
        }

        using var bucketMs = new MemoryStream();
        WriteI32(bucketMs, buckets.Count);
        for (var i = 0; i < buckets.Count; i++)
        {
            WriteI32(bucketMs, keyOffsets[i]);
            WriteI32(bucketMs, 1);
            WriteI32(bucketMs, buckets[i].EntryIdx);
        }

        using var entryMs = new MemoryStream();
        WriteI32(entryMs, entries.Count);
        foreach (var e in entries)
            WriteEntry(entryMs, e.InternalId, e.Provider, e.DepKey, e.PrimaryKey);

        return JsonSerializer.Serialize(new
        {
            m_ProviderIds = new[]
            {
                "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider",
                "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider",
            },
            m_InternalIds = internalIds,
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_KeyDataString = Convert.ToBase64String(keyMs.ToArray()),
            m_BucketDataString = Convert.ToBase64String(bucketMs.ToArray()),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = "",
        });
    }

    private static Task<BufferedCommandResult> RunUnityCliAsync(string workingDir, params string[] unityArgs)
    {
        var args = new List<string> { typeof(Program).Assembly.Location, "unity" };
        args.AddRange(unityArgs);
        return Cli.Wrap("dotnet")
            .WithWorkingDirectory(workingDir)
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken)
            .Task;
    }

    private static byte[] BuildUnityBlob(IReadOnlyList<byte[]> chunks)
    {
        using var ms = new MemoryStream();
        WriteU32(ms, (uint)chunks.Count);
        var dataStart = 4 + chunks.Count * 12;
        var curOffset = dataStart;
        foreach (var c in chunks)
        {
            WriteU32(ms, (uint)curOffset);
            WriteU32(ms, (uint)c.Length);
            WriteU32(ms, 0u);
            curOffset += c.Length;
        }

        foreach (var c in chunks)
            ms.Write(c);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticSubProgramChunk(
        uint programType,
        string[] globalKeywords,
        string[] localKeywords,
        string cbName,
        string fieldName,
        string? matrixName,
        string? textureName)
    {
        using var ms = new MemoryStream();
        WriteU32(ms, 201903010u); // version
        WriteU32(ms, programType);
        WriteU32(ms, 10u); // alu
        WriteU32(ms, 1u); // tex
        WriteU32(ms, 0u); // flow
        WriteU32(ms, 0u); // flags

        WriteU32(ms, (uint)globalKeywords.Length);
        foreach (var kw in globalKeywords)
            WriteAlignedString(ms, kw);

        WriteU32(ms, (uint)localKeywords.Length);
        foreach (var kw in localKeywords)
            WriteAlignedString(ms, kw);

        // Minimal valid DXBC header (32 bytes with length=32 at offset 24).
        var dxbc = new byte[32];
        "DXBC"u8.CopyTo(dxbc);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24, 4), 32u);
        WriteU32(ms, (uint)dxbc.Length);
        ms.Write(dxbc);

        // Params tail: srcMap, channels, constantBuffers, bindings.
        WriteU32(ms, 1u); // srcMap
        WriteU32(ms, 1u); // 1 channel
        WriteI32(ms, 0);
        WriteI32(ms, 0);

        WriteU32(ms, 1u); // 1 CB
        WriteAlignedString(ms, cbName);
        WriteI32(ms, 128);
        WriteU32(ms, 1u); // 1 field
        WriteAlignedString(ms, fieldName);
        WriteI32(ms, 0);
        WriteI32(ms, 1);
        WriteI32(ms, 4);
        WriteI32(ms, 0);
        WriteI32(ms, 0);
        WriteI32(ms, 16);

        WriteU32(ms, matrixName is null ? 0u : 1u);
        if (matrixName is not null)
        {
            WriteAlignedString(ms, matrixName);
            WriteI32(ms, 0);
            WriteI32(ms, 4);
            WriteI32(ms, 4);
            WriteI32(ms, 0);
            WriteI32(ms, 0);
            WriteI32(ms, 32);
        }

        var bindCount = 1u + (textureName is null ? 0u : 1u);
        WriteU32(ms, bindCount);
        WriteAlignedString(ms, cbName);
        WriteI32(ms, 1); // cbBinding
        WriteI32(ms, 0); // cbSlot
        WriteI32(ms, 0);

        if (textureName is not null)
        {
            WriteAlignedString(ms, textureName);
            WriteI32(ms, 0); // texture
            WriteI32(ms, 0); // tSlot
            WriteI32(ms, 0); // sSlot
            WriteI32(ms, 2); // dim
        }

        return ms.ToArray();
    }

    private static string BuildSyntheticCatalogJson(
        string bundleInternalId,
        string assetInternalId,
        string primaryKey,
        string oldGuid,
        string label)
    {
        using var keyMs = new MemoryStream();
        WriteI32(keyMs, 4); // 4 keys
        var offBundleKey = (int)keyMs.Position;
        WriteAsciiKey(keyMs, "bundle_key");
        var offPrimaryKey = (int)keyMs.Position;
        WriteAsciiKey(keyMs, primaryKey);
        var offGuidKey = (int)keyMs.Position;
        WriteAsciiKey(keyMs, oldGuid);
        var offLabelKey = (int)keyMs.Position;
        WriteAsciiKey(keyMs, label);

        using var bucketMs = new MemoryStream();
        WriteI32(bucketMs, 4);
        // Bucket 0: bundle_key -> [entry 0]
        WriteI32(bucketMs, offBundleKey);
        WriteI32(bucketMs, 1);
        WriteI32(bucketMs, 0);
        // Bucket 1: primaryKey -> [entry 1]
        WriteI32(bucketMs, offPrimaryKey);
        WriteI32(bucketMs, 1);
        WriteI32(bucketMs, 1);
        // Bucket 2: oldGuid -> [entry 1]
        WriteI32(bucketMs, offGuidKey);
        WriteI32(bucketMs, 1);
        WriteI32(bucketMs, 1);
        // Bucket 3: label -> [entry 1]
        WriteI32(bucketMs, offLabelKey);
        WriteI32(bucketMs, 1);
        WriteI32(bucketMs, 1);

        using var entryMs = new MemoryStream();
        WriteI32(entryMs, 2);
        // Entry 0: bundle (provider 0)
        WriteEntry(entryMs, internalId: 0, provider: 0, depKey: -1, primaryKey: 0);
        // Entry 1: asset (provider 1, depKey bucket 0 -> entry 0, primaryKey bucket 1)
        WriteEntry(entryMs, internalId: 1, provider: 1, depKey: 0, primaryKey: 1);

        return JsonSerializer.Serialize(new
        {
            m_ProviderIds = new[]
            {
                "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider",
                "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider",
            },
            m_InternalIds = new[] { bundleInternalId, assetInternalId },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_KeyDataString = Convert.ToBase64String(keyMs.ToArray()),
            m_BucketDataString = Convert.ToBase64String(bucketMs.ToArray()),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = "",
        });
    }

    private static void WriteAsciiKey(Stream s, string value)
    {
        s.WriteByte(0); // AsciiString
        var bytes = Encoding.ASCII.GetBytes(value);
        WriteI32(s, bytes.Length);
        s.Write(bytes);
    }

    private static void WriteEntry(Stream s, int internalId, int provider, int depKey, int primaryKey)
    {
        WriteI32(s, internalId);
        WriteI32(s, provider);
        WriteI32(s, depKey);
        WriteI32(s, 0); // depHash
        WriteI32(s, -1); // dataIndex
        WriteI32(s, primaryKey);
        WriteI32(s, 0); // resourceType
    }

    private static void WriteAlignedString(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteU32(s, (uint)bytes.Length);
        s.Write(bytes);
        var pad = ((bytes.Length + 3) & ~3) - bytes.Length;
        for (var i = 0; i < pad; i++)
            s.WriteByte(0);
    }

    private static void WriteU32(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteI32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    [Fact]
    public async Task FixSerializeRefsRejectsSymlinkedTargetFileAndPreserves64BitRid()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "sfm-symlink-rid-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(tempRoot, "project");
        var assetsDir = Path.Combine(projectDir, "Assets");
        var outsideDir = Path.Combine(tempRoot, "outside");
        Directory.CreateDirectory(assetsDir);
        Directory.CreateDirectory(outsideDir);

        try
        {
            var rid64Yaml = """
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!114 &11400000
                MonoBehaviour:
                  references:
                    version: 1
                    RefIds:
                    - rid: 5000000001
                      type: {class: Foo, ns: Demo, asm: Assembly-CSharp}

                      data:
                        value: 42
                """;
            var normalAsset = Path.Combine(assetsDir, "Normal.asset");
            await File.WriteAllTextAsync(normalAsset, rid64Yaml, TestContext.Current.CancellationToken);

            var okRes = await RunUnityCliAsync(_temp, "fix-serialize-refs", "--project", projectDir);
            Assert.True(okRes.ExitCode == 0, $"fix-serialize-refs failed: {okRes.StandardOutput}\n{okRes.StandardError}");
            var converted = await File.ReadAllTextAsync(normalAsset, TestContext.Current.CancellationToken);
            Assert.Contains("000000012a05f201:", converted);
            Assert.Contains("value: 42", converted);

            // Symlinked leaf asset must be refused rather than mutating the external target file.
            var outsideFile = Path.Combine(outsideDir, "secret.asset");
            await File.WriteAllTextAsync(outsideFile, rid64Yaml, TestContext.Current.CancellationToken);
            File.CreateSymbolicLink(Path.Combine(assetsDir, "Linked.asset"), outsideFile);

            var symRes = await RunUnityCliAsync(_temp, "fix-serialize-refs", "--project", projectDir);
            Assert.NotEqual(0, symRes.ExitCode);
            Assert.Equal(rid64Yaml, await File.ReadAllTextAsync(outsideFile, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task FixSerializeRefsProcessesUtf8BomAsset()
    {
        var projectDir = Path.Combine(_temp, "bom-project");
        var assetsDir = Path.Combine(projectDir, "Assets");
        Directory.CreateDirectory(assetsDir);

        var ridYaml = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              references:
                version: 1
                RefIds:
                - rid: 1000
                  type: {class: Foo, ns: Demo, asm: Assembly-CSharp}

                  data:
                    value: 7
            """;
        var bomAsset = Path.Combine(assetsDir, "WithBom.asset");
        await File.WriteAllTextAsync(bomAsset, ridYaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            TestContext.Current.CancellationToken);

        var res = await RunUnityCliAsync(_temp, "fix-serialize-refs", "--project", projectDir);
        Assert.Equal(0, res.ExitCode);
        var updatedBytes = await File.ReadAllBytesAsync(bomAsset, TestContext.Current.CancellationToken);
        Assert.True(updatedBytes.Length >= 3 && updatedBytes[0] == 0xEF && updatedBytes[1] == 0xBB && updatedBytes[2] == 0xBF);
        var updated = Encoding.UTF8.GetString(updatedBytes, 3, updatedBytes.Length - 3);
        Assert.Contains("000003e8:", updated);
    }

    [Fact]
    public async Task DecodeAddressablesDoesNotPolluteLabelsWithSpriteSubAssets()
    {
        var projectDir = Path.Combine(_temp, "aa-subassets");
        var uiDir = Path.Combine(projectDir, "Assets", "UI");
        Directory.CreateDirectory(uiDir);
        await File.WriteAllBytesAsync(Path.Combine(uiDir, "Icons.png"), [1, 2, 3], TestContext.Current.CancellationToken);

        var catalogPath = Path.Combine(_temp, "catalog-subassets.json");
        var manifestPath = Path.Combine(_temp, "manifest-subassets.json");

        // Sub-asset encountered BEFORE main asset, plus another sub-asset, with sub-asset GUID keys and one real label.
        var internalIds = new[]
        {
            "{RuntimePath}\\StandaloneWindows64\\ui_assets_all_1111.bundle",
            "Assets/UI/Icons.png[icon_0]",
            "Assets/UI/Icons.png",
            "Assets/UI/Icons.png[icon_1]",
        };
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
        var entries = new (int InternalId, int Provider, int DepKey, int PrimaryKey)[]
        {
            (0, 0, -1, 0),
            (1, 1, 0, 1),
            (2, 1, 0, 3),
            (3, 1, 0, 5),
        };

        using var keyMs = new MemoryStream();
        WriteI32(keyMs, buckets.Length);
        var keyOffsets = new int[buckets.Length];
        for (var i = 0; i < buckets.Length; i++)
        {
            keyOffsets[i] = (int)keyMs.Position;
            WriteAsciiKey(keyMs, buckets[i].Key);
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
        WriteI32(entryMs, entries.Length);
        foreach (var e in entries)
            WriteEntry(entryMs, e.InternalId, e.Provider, e.DepKey, e.PrimaryKey);

        var catalogJson = JsonSerializer.Serialize(new
        {
            m_ProviderIds = new[]
            {
                "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider",
                "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider",
            },
            m_InternalIds = internalIds,
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_KeyDataString = Convert.ToBase64String(keyMs.ToArray()),
            m_BucketDataString = Convert.ToBase64String(bucketMs.ToArray()),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = "",
        });
        await File.WriteAllTextAsync(catalogPath, catalogJson, TestContext.Current.CancellationToken);

        var res = await RunUnityCliAsync(
            _temp,
            "decode-addressables",
            "--catalog", catalogPath,
            "--project", projectDir,
            "--out-manifest", manifestPath);
        Assert.Equal(0, res.ExitCode);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, TestContext.Current.CancellationToken));
        var manifestEntries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
        Assert.Single(manifestEntries);
        Assert.Equal("Assets/UI/Icons.png", manifestEntries[0].GetProperty("address").GetString());
        var labels = manifestEntries[0].GetProperty("labels").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["UI"], labels);
    }

    [Fact]
    public async Task ExtractShadersRecordsParseErrorAndExitsNonZeroOnMalformedSubProgram()
    {
        var primaryRoot = Path.Combine(_temp, "shader-bad-primary");
        var outDir = Path.Combine(_temp, "shader-bad-out");
        var dbPath = Path.Combine(_temp, "shader-bad.sqlite");
        Directory.CreateDirectory(primaryRoot);

        // Single blob entry containing a truncated 8-byte ShaderSubProgram header.
        var truncatedChunk = new byte[8];
        var seg0 = new MemoryStream();
        WriteU32(seg0, 1); // count
        WriteU32(seg0, 16); // offset right after table (4 + 12)
        WriteU32(seg0, (uint)truncatedChunk.Length);
        WriteU32(seg0, 0); // segIdx
        seg0.Write(truncatedChunk);
        var seg0Bytes = seg0.ToArray();
        var compressed = new byte[LZ4Codec.MaximumOutputSize(seg0Bytes.Length)];
        var compLen = LZ4Codec.Encode(seg0Bytes, 0, seg0Bytes.Length, compressed, 0, compressed.Length);
        var blobPayload = compressed[..compLen];

        var shaderJsonPath = Path.Combine(primaryRoot, "Bad.json");
        var shaderObj = new
        {
            m_Platforms = new[] { 4 },
            m_Offsets = new[] { new[] { 0 } },
            m_CompressedLengths = new[] { new[] { blobPayload.Length } },
            m_DecompressedLengths = new[] { new[] { seg0Bytes.Length } },
            m_CompressedBlob = Convert.ToBase64String(blobPayload),
            m_ParsedForm = new
            {
                m_PropInfo = new { m_Props = Array.Empty<object>() },
                m_SubShaders = new[]
                {
                    new
                    {
                        m_Passes = new[]
                        {
                            new
                            {
                                m_Type = 0,
                                m_NameIndices = Array.Empty<object>(),
                                m_State = new { m_Name = "Pass0" },
                                m_ProgVertex = new
                                {
                                    m_SubPrograms = new[]
                                    {
                                        new { m_BlobIndex = 0, m_GpuProgramType = 15, m_KeywordIndices = Array.Empty<int>() },
                                    },
                                },
                                m_ProgFragment = new { m_SubPrograms = Array.Empty<object>() },
                            },
                        },
                    },
                },
            },
        };
        await File.WriteAllTextAsync(shaderJsonPath, JsonSerializer.Serialize(shaderObj), TestContext.Current.CancellationToken);

        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE shaders (name TEXT, json_path TEXT, fallback_name TEXT);
                INSERT INTO shaders (name, json_path, fallback_name) VALUES ('Custom/BadShader', 'Bad.json', '');
                """;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var res = await RunUnityCliAsync(
            _temp,
            "extract-shaders",
            "--unity-db", dbPath,
            "--primary-root", primaryRoot,
            "--out-dir", outDir,
            "--name-prefix", "Custom/");
        Assert.Equal(1, res.ExitCode);
        Assert.True(!string.IsNullOrWhiteSpace(res.StandardOutput), $"Expected JSON summary on stdout, stderr={res.StandardError}");
        using var summary = JsonDocument.Parse(res.StandardOutput);
        Assert.Equal(1, summary.RootElement.GetProperty("parseErrors").GetInt32());
    }
}
