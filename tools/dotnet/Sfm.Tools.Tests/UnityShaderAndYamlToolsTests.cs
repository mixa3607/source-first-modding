using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;
using Sfm.Common.Models;
using CommonModels = Sfm.Common.Models;
using Sfm.Tools.Services.Unity.Shaders;
using ToolsShaders = Sfm.Tools.Services.Unity.Shaders;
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
    public void UnityShaderHashIgnoresVolatileEditorDataHashAndGpuProgramId()
    {
        using var docA = JsonDocument.Parse("""
        {
          "m_CompressedBlob": "AAAA",
          "m_ParsedForm": {
            "m_SubShaders": [{
              "m_Passes": [{
                "m_EditorDataHash": [{ "m_Bytes__0": 60, "m_Bytes__1": 164 }],
                "m_State": { "m_GpuProgramID": 59264, "m_ZTest": { "m_Value": 0 } }
              }]
            }]
          }
        }
        """);
        using var docB = JsonDocument.Parse("""
        {
          "m_CompressedBlob": "AAAA",
          "m_ParsedForm": {
            "m_SubShaders": [{
              "m_Passes": [{
                "m_EditorDataHash": [{ "m_Bytes__0": 156, "m_Bytes__1": 33 }],
                "m_State": { "m_GpuProgramID": 99999, "m_ZTest": { "m_Value": 0 } }
              }]
            }]
          }
        }
        """);
        using var docChanged = JsonDocument.Parse("""
        {
          "m_CompressedBlob": "AAAA",
          "m_ParsedForm": {
            "m_SubShaders": [{
              "m_Passes": [{
                "m_EditorDataHash": [{ "m_Bytes__0": 156, "m_Bytes__1": 33 }],
                "m_State": { "m_GpuProgramID": 99999, "m_ZTest": { "m_Value": 4 } }
              }]
            }]
          }
        }
        """);

        Assert.Equal(UnityShaderHash.ComputeSourceSha256(docA.RootElement), UnityShaderHash.ComputeSourceSha256(docB.RootElement));
        Assert.NotEqual(UnityShaderHash.ComputeSourceSha256(docA.RootElement), UnityShaderHash.ComputeSourceSha256(docChanged.RootElement));
    }

    [Fact]
    public async Task ExtractShadersParsesBinaryParamsAndDetectsCoOccurringKeywords()
    {
        // Unity 2020.3 format (m_SubPrograms, single-segment LZ4 blob).
        var vsChunk = BuildUnity2020SubProgram(
            programType: 18,
            globalKeywords: ["_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE"],
            cbName: "UnityPerMaterial",
            fieldName: "_WindSpeed",
            matrixName: "unity_ObjectToWorld",
            textureName: null);
        var psChunk = BuildUnity2020SubProgram(
            programType: 18,
            globalKeywords: ["FOG_EXP2"],
            cbName: "UnityPerMaterial",
            fieldName: "_BaseColor",
            matrixName: null,
            textureName: "_MainTex");

        var blob = BuildSingleSegmentBlob([vsChunk, psChunk]);
        var comp = CompressLz4(blob);

        var shaderJson = new
        {
            m_CompressedBlob = Convert.ToBase64String(comp),
            m_Offsets = new[] { new[] { 0 } },
            m_CompressedLengths = new[] { new[] { comp.Length } },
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
                            m_Name = "_BaseColor", m_Description = "Base Color", m_Type = 0, m_Flags = 0u,
                            m_DefValue_0_ = 1.0, m_DefValue_1_ = 1.0, m_DefValue_2_ = 1.0, m_DefValue_3_ = 1.0,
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
                                m_ProgVertex = new { m_SubPrograms = new[] { new { m_BlobIndex = 0, m_GlobalKeywordIndices = new[] { 0, 1 }, m_LocalKeywordIndices = Array.Empty<int>() } } },
                                m_ProgFragment = new { m_SubPrograms = new[] { new { m_BlobIndex = 1, m_GlobalKeywordIndices = new[] { 2 }, m_LocalKeywordIndices = Array.Empty<int>() } } },
                            },
                        },
                    },
                },
            },
        };

        using var metaDoc = await ExtractSingleShaderAndLoadMetaAsync(
            "unity2020", "Custom/Test", "shaders/Custom_Test.json", "Hidden/Fallback", shaderJson);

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
        // Unity 2022.3 format (m_PlayerSubPrograms + m_CommonParameters, multi-segment LZ4 blob).
        var vsParamBlob = WriteBytes(ms =>
        {
            WriteU32(ms, 202012090);
            WriteU32(ms, 1); // cbCount
            WriteAlignedString(ms, "$Globals");
            WriteI32(ms, 32);
            WriteU32(ms, 1); // fieldCount
            WriteCbParam(ms, "_Color", rows: 1, cols: 4, byteOffset: 0);
            WriteU32(ms, 0); // structCount
            WriteU32(ms, 1); // bindCount
            WriteCbBinding(ms, "$Globals");
        });
        var vsSubProg = BuildUnity2022SubProgram(programType: 15, tex: 0, flags: 2, dxbcSize: 48, prefixBytes: 12, srcMap: 1, chCount: 1);
        var psParamBlob = WriteBytes(ms =>
        {
            WriteU32(ms, 202012090);
            WriteU32(ms, 0);
            WriteU32(ms, 0);
        });
        var psSubProg = BuildUnity2022SubProgram(programType: 17, tex: 1, flags: 1, dxbcSize: 40, prefixBytes: 8, srcMap: 0, chCount: 0);

        var (base64Blob, comp0Len, comp1Len, seg0Len, seg1Len) = BuildTwoSegmentBlob(vsParamBlob, vsSubProg, psParamBlob, psSubProg);

        var shaderJson = new
        {
            m_Platforms = new[] { 15, 4 }, // D3D11 is at platform index 1
            m_CompressedBlob = base64Blob,
            m_Offsets = new[] { new[] { 0 }, new[] { 0, comp0Len } },
            m_CompressedLengths = new[] { new[] { 0 }, new[] { comp0Len, comp1Len } },
            m_DecompressedLengths = new[] { new[] { 0 }, new[] { seg0Len, seg1Len } },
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
                                    m_PlayerSubPrograms = D3D11PlayerSlots(
                                        new { m_BlobIndex = 99, m_GpuProgramType = 5, m_KeywordIndices = Array.Empty<int>() }, // non-D3D11 ignored
                                        new { m_BlobIndex = 1, m_GpuProgramType = 15, m_KeywordIndices = Array.Empty<int>() }),
                                    m_ParameterBlobIndices = D3D11ParamSlots(99, 0),
                                    m_CommonParameters = new
                                    {
                                        m_ConstantBuffers = new[]
                                        {
                                            new
                                            {
                                                m_NameIndex = 0, m_Size = 176,
                                                m_VectorParams = Array.Empty<object>(),
                                                m_MatrixParams = new[] { new { m_NameIndex = 1, m_OffsetInConstantBuffer = 0, m_RowCount = 4, m_ArraySize = 0, m_Type = 0 } },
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
                                    m_PlayerSubPrograms = D3D11PlayerSlots(
                                        new { m_BlobIndex = 3, m_GpuProgramType = 17, m_KeywordIndices = Array.Empty<int>() }),
                                    m_ParameterBlobIndices = D3D11ParamSlots(2),
                                    m_CommonParameters = new
                                    {
                                        m_ConstantBuffers = Array.Empty<object>(),
                                        m_ConstantBufferBindings = Array.Empty<object>(),
                                        m_TextureParams = new[] { new { m_NameIndex = 2, m_Index = 0, m_SamplerIndex = 0, m_Dim = 2 } },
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

        using var metaDoc = await ExtractSingleShaderAndLoadMetaAsync(
            "unity2022", "Custom/Unity2022", "shaders/Custom_Unity2022.json", "", shaderJson);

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

    private async Task<JsonDocument> ExtractSingleShaderAndLoadMetaAsync(
        string fixtureName,
        string shaderName,
        string relJsonPath,
        string fallbackName,
        object shaderJsonObj)
    {
        var ct = TestContext.Current.CancellationToken;
        var primaryRoot = Path.Combine(_temp, $"primary-{fixtureName}");
        var outDir = Path.Combine(_temp, $"out-{fixtureName}");
        var dbPath = Path.Combine(_temp, $"{fixtureName}.sqlite");
        var fullJsonPath = Path.Combine(primaryRoot, relJsonPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullJsonPath)!);
        await File.WriteAllTextAsync(fullJsonPath, JsonSerializer.Serialize(shaderJsonObj), ct);

        await using (var con = new SqliteConnection($"Data Source={dbPath}"))
        {
            await con.OpenAsync(ct);
            await using var cmd = con.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE shaders (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    json_path TEXT NOT NULL,
                    fallback_name TEXT NOT NULL,
                    properties_json TEXT NOT NULL DEFAULT '[]'
                );
                INSERT INTO shaders (name, json_path, fallback_name) VALUES ($name, $path, $fallback);
                """;
            cmd.Parameters.AddWithValue("$name", shaderName);
            cmd.Parameters.AddWithValue("$path", relJsonPath);
            cmd.Parameters.AddWithValue("$fallback", fallbackName);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Run with --no-decompile so tests stay isolated from host vendor/3dmigoto.
        var res = await Cli.Wrap("dotnet")
            .WithWorkingDirectory(_temp)
            .WithArguments([
                typeof(Program).Assembly.Location, "unity", "extract-shaders",
                "--unity-db", dbPath,
                "--primary-root", primaryRoot,
                "--out-dir", outDir,
                "--name-prefix", "Custom/",
                "--no-decompile",
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(ct);
        Assert.Equal(0, res.ExitCode);

        using var summaryDoc = JsonDocument.Parse(res.StandardOutput);
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("shadersExtracted").GetInt32());
        Assert.Equal(2, summaryDoc.RootElement.GetProperty("dxbcExtracted").GetInt32());
        Assert.Equal(0, summaryDoc.RootElement.GetProperty("parseErrors").GetInt32());
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("vsWithConstantBuffers").GetInt32());
        Assert.Equal(JsonValueKind.Null, summaryDoc.RootElement.GetProperty("decompilerUsed").ValueKind);
        Assert.Equal(0, summaryDoc.RootElement.GetProperty("decompiledFailed").GetInt32());

        var metaPath = Path.Combine(outDir, shaderName.Replace("/", "__", StringComparison.Ordinal), "meta.json");
        Assert.True(File.Exists(metaPath));
        return JsonDocument.Parse(await File.ReadAllTextAsync(metaPath, ct));
    }

    private static object[] D3D11PlayerSlots(params object[] d3d11Entries) =>
        [Array.Empty<object>(), Array.Empty<object>(), Array.Empty<object>(), d3d11Entries];

    private static int[][] D3D11ParamSlots(params int[] d3d11Indices) =>
        [[], [], [], d3d11Indices];

    private static byte[] CompressLz4(byte[] data)
    {
        var compressed = new byte[LZ4Codec.MaximumOutputSize(data.Length)];
        var len = LZ4Codec.Encode(data, 0, data.Length, compressed, 0, compressed.Length);
        return compressed[..len];
    }

    private static byte[] MakeDxbc(int totalSize)
    {
        var dxbc = new byte[totalSize];
        "DXBC"u8.CopyTo(dxbc);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24, 4), (uint)totalSize);
        return dxbc;
    }

    private static byte[] BuildSingleSegmentBlob(IReadOnlyList<byte[]> chunks) => WriteBytes(ms =>
    {
        WriteU32(ms, (uint)chunks.Count);
        var curOffset = 4 + chunks.Count * 12;
        foreach (var c in chunks)
        {
            WriteU32(ms, (uint)curOffset);
            WriteU32(ms, (uint)c.Length);
            WriteU32(ms, 0u);
            curOffset += c.Length;
        }

        foreach (var c in chunks)
            ms.Write(c);
    });

    private static (string Base64, int Comp0Len, int Comp1Len, int Seg0Len, int Seg1Len) BuildTwoSegmentBlob(params byte[][] payloads)
    {
        var offsets = new int[payloads.Length];
        var seg1 = WriteBytes(ms =>
        {
            for (var i = 0; i < payloads.Length; i++)
            {
                offsets[i] = (int)ms.Position;
                ms.Write(payloads[i]);
            }
        });
        var seg0 = WriteBytes(ms =>
        {
            WriteU32(ms, (uint)payloads.Length);
            for (var i = 0; i < payloads.Length; i++)
            {
                WriteU32(ms, (uint)offsets[i]);
                WriteU32(ms, (uint)payloads[i].Length);
                WriteU32(ms, 1u);
            }
        });

        var comp0 = CompressLz4(seg0);
        var comp1 = CompressLz4(seg1);
        return (Convert.ToBase64String([.. comp0, .. comp1]), comp0.Length, comp1.Length, seg0.Length, seg1.Length);
    }

    private static byte[] BuildUnity2020SubProgram(
        uint programType,
        string[] globalKeywords,
        string cbName,
        string fieldName,
        string? matrixName,
        string? textureName) => WriteBytes(ms =>
    {
        WriteU32(ms, 201903010u);
        WriteU32(ms, programType);
        WriteU32(ms, 10u); // alu
        WriteU32(ms, 1u);  // tex
        WriteU32(ms, 0u);  // flow
        WriteU32(ms, 0u);  // flags

        WriteU32(ms, (uint)globalKeywords.Length);
        foreach (var kw in globalKeywords)
            WriteAlignedString(ms, kw);
        WriteU32(ms, 0u); // localKeywords

        var dxbc = MakeDxbc(32);
        WriteU32(ms, (uint)dxbc.Length);
        ms.Write(dxbc);

        WriteU32(ms, 1u); // srcMap
        WriteU32(ms, 1u); // 1 channel
        WriteI32(ms, 0);
        WriteI32(ms, 0);

        WriteU32(ms, 1u); // 1 CB
        WriteAlignedString(ms, cbName);
        WriteI32(ms, 128);
        WriteU32(ms, 1u); // 1 field
        WriteCbParam(ms, fieldName, rows: 1, cols: 4, byteOffset: 16);

        WriteU32(ms, matrixName is null ? 0u : 1u);
        if (matrixName is not null)
            WriteCbParam(ms, matrixName, rows: 4, cols: 4, byteOffset: 32);

        WriteU32(ms, 1u + (textureName is null ? 0u : 1u));
        WriteCbBinding(ms, cbName);
        if (textureName is not null)
        {
            WriteAlignedString(ms, textureName);
            WriteI32(ms, 0); // texture
            WriteI32(ms, 0); // tSlot
            WriteI32(ms, 0); // sSlot
            WriteI32(ms, 2); // dim
        }
    });

    private static byte[] BuildUnity2022SubProgram(
        uint programType, uint tex, uint flags, int dxbcSize, int prefixBytes, uint srcMap, uint chCount) => WriteBytes(ms =>
    {
        WriteU32(ms, 202012090u);
        WriteU32(ms, programType);
        WriteU32(ms, 4u);
        WriteU32(ms, tex);
        WriteU32(ms, 0u);
        WriteU32(ms, flags);
        WriteU32(ms, 0u); // unified kwCount

        var dxbc = MakeDxbc(dxbcSize);
        var code = new byte[prefixBytes + dxbc.Length];
        dxbc.CopyTo(code, prefixBytes);
        WriteU32(ms, (uint)code.Length);
        ms.Write(code);

        WriteU32(ms, srcMap);
        WriteU32(ms, chCount);
        for (var i = 0; i < chCount; i++)
        {
            WriteI32(ms, 0);
            WriteI32(ms, 0);
        }
    });

    private static void WriteCbParam(Stream s, string name, int rows, int cols, int byteOffset)
    {
        WriteAlignedString(s, name);
        WriteI32(s, 0);
        WriteI32(s, rows);
        WriteI32(s, cols);
        WriteI32(s, 0);
        WriteI32(s, 0);
        WriteI32(s, byteOffset);
    }

    private static void WriteCbBinding(Stream s, string name)
    {
        WriteAlignedString(s, name);
        WriteI32(s, 1); // CB binding
        WriteI32(s, 0);
        WriteI32(s, 0);
    }

    private static byte[] WriteBytes(Action<MemoryStream> write)
    {
        using var ms = new MemoryStream();
        write(ms);
        return ms.ToArray();
    }

    [Fact]
    public void ShaderSubProgramParamsDeserializesBindingsAndAnnotatesHlsl()
    {
        const string bindingsJson = """
            {
              "cbBindings": [{ "name": "$Globals", "cbSlot": 0 }],
              "constantBuffers": [
                {
                  "name": "$Globals",
                  "size": 32,
                  "fields": [{ "name": "_Tint", "offset": 16, "rows": 1, "cols": 4, "arraySize": 0 }],
                  "matrices": []
                }
              ],
              "textures": [{ "name": "_MainTex", "tSlot": 0, "sSlot": 0, "dim": 2 }]
            }
            """;
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var parsed = JsonSerializer.Deserialize<ShaderSubProgramParams>(bindingsJson, opts);
        Assert.NotNull(parsed);
        Assert.Single(parsed.CbBindings);
        Assert.Single(parsed.ConstantBuffers);
        Assert.Single(parsed.Textures);

        var annotator = new UnityShaderHlslAnnotator();
        const string rawHlsl = "cbuffer cb0 : register(b0) { float4 cb0[2]; }\nvoid main() { float4 x = cb0[1].xyzw; }";
        var annotated = annotator.AnnotateHlsl(rawHlsl, parsed);
        Assert.Contains("_Tint", annotated, StringComparison.Ordinal);
        Assert.Contains("_MainTex", annotated, StringComparison.Ordinal);
    }

    [Fact]
    public void AnnotateHlslAnnotatesStructuredBuffersUavsSamplersAndComputeHeader()
    {
        var annotator = new UnityShaderHlslAnnotator();
        var stageParams = new ShaderStageParams(
            CbBindings: [new CommonModels.ShaderCbBinding("$Globals", 0)],
            ConstantBuffers:
            [
                new CommonModels.ShaderConstantBuffer(
                    "$Globals",
                    16,
                    [new CommonModels.ShaderBufferField("_Scale", 0, 1, 4, 0)],
                    []),
            ],
            Textures: [new CommonModels.ShaderTextureBinding("_Albedo", 2, 0)],
            Buffers:
            [
                new CommonModels.ShaderSlotBinding("_PositionBuffer", 0),
                new CommonModels.ShaderSlotBinding("_ColorBuffer", 1),
            ],
            Uavs: [new CommonModels.ShaderSlotBinding("_OutBuffer", 0)]);

        const string hlsl = """
            r1.x = t0[r0.x].val[0/4];
            o5.x = t1[r0.x].val[0/4];
            r2 = t2.Sample(s0_s, r0.xy);
            u0[r0.x].val[0/4] = r1.x;
            atomic_iadd u0, r0.x, r1.x
            store_uav_typed u0.xyzw, r0.xy, r2
            """;

        var annotated = annotator.AnnotateHlsl(hlsl, stageParams);
        Assert.Contains("t0 (buffer) = _PositionBuffer", annotated, StringComparison.Ordinal);
        Assert.Contains("t1 (buffer) = _ColorBuffer", annotated, StringComparison.Ordinal);
        Assert.Contains("u0 (uav) = _OutBuffer", annotated, StringComparison.Ordinal);
        Assert.Contains("s0_s (sampler) = sampler_Albedo", annotated, StringComparison.Ordinal);
        Assert.Contains("t0=_PositionBuffer", annotated, StringComparison.Ordinal);
        Assert.Contains("t1=_ColorBuffer", annotated, StringComparison.Ordinal);
        Assert.Contains("s0_s=sampler_Albedo", annotated, StringComparison.Ordinal);
        Assert.Contains("u0=_OutBuffer", annotated, StringComparison.Ordinal);

        var computeParams = new ComputeKernelParams();
        computeParams.Textures.Add(new ComputeResourceBinding("_Source", 0, -1, 2));
        computeParams.BuiltinSamplers.Add(new ComputeBuiltinSampler(85, 0, "sampler_LinearClamp"));
        computeParams.OutBuffers.Add(new ComputeResourceBinding("_HistogramBuffer", 0, -1, -1));

        var annotatedCs = annotator.AnnotateComputeHlsl(
            "r0 = t0.SampleLevel(s0_s, vThreadID.xy, 0);\natomic_iadd u0, r0.x, l(1)\n",
            computeParams,
            [16u, 16u, 1u]);
        Assert.Contains("[numthreads(16, 16, 1)]", annotatedCs, StringComparison.Ordinal);
        Assert.Contains("vThreadID=SV_DispatchThreadID", annotatedCs, StringComparison.Ordinal);
        Assert.Contains("s0_s (sampler) = sampler_LinearClamp (builtin)", annotatedCs, StringComparison.Ordinal);
        Assert.Contains("u0=_HistogramBuffer", annotatedCs, StringComparison.Ordinal);
    }

    [Fact]
    public void VerificationReportsRoundTripAllCollectionsAndErrorsThroughSystemTextJson()
    {
        var writeOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var readOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

        var graphicsReport = new ShaderVerificationReport(
            Shader: "Custom/Test",
            Passed: false,
            ElapsedMs: 123,
            GlobalErrors: ["Global preprocess warning"],
            Variants:
            [
                new VariantVerificationReport
                {
                    Pass = 0,
                    Tag = "base",
                    Keywords = ["FOG_EXP2"],
                    Passed = false,
                    VsCompileOk = false,
                    PsCompileOk = true,
                    VsDxbcBytes = 0,
                    PsDxbcBytes = 512,
                    OrigVsDxbcBytes = 256,
                    OrigPsDxbcBytes = 512,
                    GsCompileOk = true,
                    GsDxbcBytes = 128,
                    OrigGsDxbcBytes = 128,
                    LinkageIssues = ["TEXCOORD1 missing"],
                    MissingBindings = ["VS missing buffer '_PositionBuffer'"],
                    WarpOk = false,
                    WarpChannelMae = [0.01, 0.02, 0.03, 0.04],
                    WarpProbeMode = "negative",
                    WarpPsInvocationsOrig = 4096,
                    WarpPsInvocationsNew = 4096,
                    BindingHints = ["orig-only buffers: _PositionBuffer"],
                    Errors = ["VS compile failed: L42: undeclared identifier 'foo'"],
                },
            ]);

        var graphicsJson = JsonSerializer.Serialize(graphicsReport, writeOpts);
        var graphicsRoundTrip = JsonSerializer.Deserialize<ShaderVerificationReport>(graphicsJson, readOpts);
        Assert.NotNull(graphicsRoundTrip);
        Assert.Equal(["Global preprocess warning"], graphicsRoundTrip.GlobalErrors);
        Assert.Single(graphicsRoundTrip.Variants);
        Assert.Equal(["VS compile failed: L42: undeclared identifier 'foo'"], graphicsRoundTrip.Variants[0].Errors);
        Assert.NotNull(graphicsRoundTrip.Variants[0].WarpChannelMae);
        Assert.Equal([0.01, 0.02, 0.03, 0.04], graphicsRoundTrip.Variants[0].WarpChannelMae!);
        Assert.Equal(["TEXCOORD1 missing"], graphicsRoundTrip.Variants[0].LinkageIssues);
        Assert.Equal(["VS missing buffer '_PositionBuffer'"], graphicsRoundTrip.Variants[0].MissingBindings);
        Assert.Equal(true, graphicsRoundTrip.Variants[0].GsCompileOk);

        var computeReport = new ComputeVerificationReport(
            Shader: "ExposureHistogram",
            Passed: false,
            ElapsedMs: 45,
            GlobalErrors: ["Kernel KMissing not found"],
            Kernels:
            [
                new ComputeKernelVerificationReport
                {
                    Kernel = "KEyeHistogram",
                    Tag = "base",
                    Keywords = [],
                    Passed = false,
                    CsCompileOk = true,
                    CsDxbcBytes = 900,
                    OrigCsDxbcBytes = 920,
                    ThreadGroupSizeOrig = [16u, 16u, 1u],
                    ThreadGroupSizeNew = [16u, 16u, 1u],
                    WarpOk = false,
                    UavDiffs =
                    [
                        new ComputeUavDiffReport
                        {
                            Name = "_HistogramBuffer",
                            OrigSlot = 0,
                            NewSlot = 0,
                            Kind = "RWStructuredBuffer",
                            Ok = false,
                            TotalElements = 128,
                            ModifiedOrig = 64,
                            ModifiedNew = 60,
                            BitwiseMismatches = 4,
                            Mae = 0.0,
                            MaxAbsErr = 0.0,
                            MatchRatio1e3 = 0.96875,
                            WorstSample = "_HistogramBuffer[12] orig=5 new=3",
                        },
                    ],
                    Errors = ["UAV '_HistogramBuffer' has 4 bitwise mismatch(es)"],
                },
            ]);

        var computeJson = JsonSerializer.Serialize(computeReport, writeOpts);
        var computeRoundTrip = JsonSerializer.Deserialize<ComputeVerificationReport>(computeJson, readOpts);
        Assert.NotNull(computeRoundTrip);
        Assert.Equal(["Kernel KMissing not found"], computeRoundTrip.GlobalErrors);
        Assert.Single(computeRoundTrip.Kernels);
        Assert.Equal(["UAV '_HistogramBuffer' has 4 bitwise mismatch(es)"], computeRoundTrip.Kernels[0].Errors);
        Assert.NotNull(computeRoundTrip.Kernels[0].ThreadGroupSizeOrig);
        Assert.Equal([16u, 16u, 1u], computeRoundTrip.Kernels[0].ThreadGroupSizeOrig!);
        Assert.NotNull(computeRoundTrip.Kernels[0].UavDiffs);
        Assert.Single(computeRoundTrip.Kernels[0].UavDiffs!);
        Assert.Equal(4, computeRoundTrip.Kernels[0].UavDiffs![0].BitwiseMismatches);
    }

    [Fact]
    public void UnityShaderBlobParserExpandsStructParameterArraysIn2021BlobAndCommonParams()
    {
        // 1. Parameter blob (Unity 2021+): StructParameter array _Lights[3] (stride 16) at offset 32.
        using var ms = new MemoryStream();
        WriteU32(ms, 1u); // version
        WriteU32(ms, 1u); // cbCount
        WriteAlignedString(ms, "LightBuf");
        WriteI32(ms, 80); // cb size
        WriteU32(ms, 0u); // fieldCount
        WriteU32(ms, 1u); // structCount
        WriteAlignedString(ms, "_Lights");
        WriteI32(ms, 32); // structOffset
        WriteI32(ms, 3);  // structArraySize
        WriteI32(ms, 16); // structSize
        WriteU32(ms, 1u); // memberCount
        // Member: color (float4) at relative offset 0
        WriteAlignedString(ms, "color");
        WriteI32(ms, 0); // type=Float
        WriteI32(ms, 1); // rows
        WriteI32(ms, 4); // cols
        WriteI32(ms, 0); // arraySize
        WriteI32(ms, 0); // offset
        WriteU32(ms, 0u); // bindingCount

        var paramBlob = ms.ToArray();
        using var chunkMs = new MemoryStream();
        WriteU32(chunkMs, 202012090u); // Unity 2021+ subprogram version
        for (var i = 0; i < 5; i++)
            WriteU32(chunkMs, 0u);
        WriteU32(chunkMs, 0u); // keywords count
        WriteU32(chunkMs, 0u); // code bytes len
        var chunk = chunkMs.ToArray();

        var merged = UnityShaderBlobParser.ParseSubProgramEntry(
            chunk: chunk,
            paramBlob: paramBlob);
        var cb = Assert.Single(merged.Params.ConstantBuffers);
        Assert.Equal(3, cb.Fields.Count);
        Assert.Equal(32, cb.Fields[0].Offset);
        Assert.Equal(48, cb.Fields[1].Offset);
        Assert.Equal(64, cb.Fields[2].Offset);

        // 2. CommonParameters JSON with m_StructParams (array of 2 structs, stride 16)
        const string commonJson = """
            {
              "m_ConstantBuffers": [
                {
                  "m_NameIndex": 0,
                  "m_Size": 64,
                  "m_VectorParams": [],
                  "m_MatrixParams": [],
                  "m_StructParams": [
                    {
                      "m_NameIndex": 1,
                      "m_Index": 16,
                      "m_ArraySize": 2,
                      "m_StructSize": 16,
                      "m_VectorMembers": [
                        { "m_NameIndex": 2, "m_OffsetInConstantBuffer": 0, "m_Dim": 4, "m_ArraySize": 0, "m_Type": 0 }
                      ],
                      "m_MatrixMembers": []
                    }
                  ]
                }
              ]
            }
            """;
        using var doc = JsonDocument.Parse(commonJson);
        var names = new Dictionary<int, string> { [0] = "LightBuf", [1] = "_Lights", [2] = "pos" };
        var fromCommon = UnityShaderBlobParser.ParseSubProgramEntry(
            chunk: chunk,
            paramBlob: default,
            commonParameters: doc.RootElement,
            invNameIndices: names);
        var commonCb = Assert.Single(fromCommon.Params.ConstantBuffers);
        Assert.Equal(2, commonCb.Fields.Count);
        Assert.Equal(16, commonCb.Fields[0].Offset);
        Assert.Equal(32, commonCb.Fields[1].Offset);
    }

    [Fact]
    public void UnityComputeHashIncludesConstantBufferMatrices()
    {
        var p1 = new ComputeKernelParams();
        p1.ConstantBuffers.Add(new ToolsShaders.ShaderConstantBuffer(
            "$Globals", 64, [], [new ShaderMatrixField("_MatA", 0, "[0]", 4, 4, 0)]));
        var p2 = new ComputeKernelParams();
        p2.ConstantBuffers.Add(new ToolsShaders.ShaderConstantBuffer(
            "$Globals", 64, [], [new ShaderMatrixField("_MatB", 0, "[0]", 4, 4, 0)]));

        var k1 = new ComputeKernelMeta(0, "CSMain", [], [], [], [new ComputeVariantMeta("base", [], [8u, 8u, 1u], 0u, "a.dxbc", "a.hlsl", 4, p1)]);
        var k2 = new ComputeKernelMeta(0, "CSMain", [], [], [], [new ComputeVariantMeta("base", [], [8u, 8u, 1u], 0u, "a.dxbc", "a.hlsl", 4, p2)]);

        var h1 = UnityComputeHash.ComputeSourceSha256("Test", [(k1, [new byte[] { 1, 2, 3, 4 }])]);
        var h2 = UnityComputeHash.ComputeSourceSha256("Test", [(k2, [new byte[] { 1, 2, 3, 4 }])]);
        Assert.NotEqual(h1, h2);
    }

    [Fact]
    public void UnityShaderBlobParserReadsIsMatrixAndArraySizeInParamBlob()
    {
        using var ms = new MemoryStream();
        WriteU32(ms, 202012090u);
        WriteU32(ms, 1u); // cbCount
        WriteAlignedString(ms, "UnityStereoGlobals");
        WriteI32(ms, 1088);
        WriteU32(ms, 3u); // fieldCount

        // Matrix array: unity_StereoMatrixVP[2] (isMatrix=1, arraySize=2, offset=384)
        WriteAlignedString(ms, "unity_StereoMatrixVP");
        WriteI32(ms, 0); // type=Float
        WriteI32(ms, 4); // rows
        WriteI32(ms, 4); // cols
        WriteI32(ms, 1); // isMatrix
        WriteI32(ms, 2); // arraySize
        WriteI32(ms, 384); // offset

        // Single matrix: unity_MatrixVP (isMatrix=1, arraySize=0, offset=272)
        WriteAlignedString(ms, "unity_MatrixVP");
        WriteI32(ms, 0);
        WriteI32(ms, 4);
        WriteI32(ms, 4);
        WriteI32(ms, 1); // isMatrix
        WriteI32(ms, 0); // arraySize
        WriteI32(ms, 272);

        // Vector array: unity_LightColor[8] (isMatrix=0, arraySize=8, offset=112)
        WriteAlignedString(ms, "unity_LightColor");
        WriteI32(ms, 0);
        WriteI32(ms, 1);
        WriteI32(ms, 4);
        WriteI32(ms, 0); // isMatrix
        WriteI32(ms, 8); // arraySize
        WriteI32(ms, 112);

        WriteU32(ms, 0u); // structCount
        WriteU32(ms, 0u); // bindCount

        using var chunkMs = new MemoryStream();
        WriteU32(chunkMs, 202012090u);
        for (var i = 0; i < 5; i++)
            WriteU32(chunkMs, 0u);
        WriteU32(chunkMs, 0u);
        WriteU32(chunkMs, 0u);

        var parsed = UnityShaderBlobParser.ParseSubProgramEntry(chunkMs.ToArray(), ms.ToArray());
        var cb = Assert.Single(parsed.Params.ConstantBuffers);
        Assert.Equal(2, cb.Matrices.Count);
        Assert.Equal(2, cb.Matrices.Single(m => m.Name == "unity_StereoMatrixVP").ArraySize);
        Assert.Equal(0, cb.Matrices.Single(m => m.Name == "unity_MatrixVP").ArraySize);
        var lightColor = Assert.Single(cb.Fields);
        Assert.Equal("unity_LightColor", lightColor.Name);
        Assert.Equal(8, lightColor.ArraySize);
    }

    [Fact]
    public void UnityShaderVariantSelectorPicksStereoVariantsPerPassAndSoftParticlesStereo()
    {
        static ResolvedShaderSubProgram MakeVariant(int blobIndex, params string[] keywords)
        {
            using var doc = JsonDocument.Parse($$"""{"m_BlobIndex": {{blobIndex}}}""");
            return new ResolvedShaderSubProgram(
                new ShaderSubProgramRef(doc.RootElement.Clone(), null),
                [.. keywords]);
        }

        List<ResolvedShaderSubProgram> pass0 =
        [
            MakeVariant(1),
            MakeVariant(2, "FOG_EXP2"),
            MakeVariant(3, "SOFTPARTICLES_ON"),
            MakeVariant(4, "STEREO_INSTANCING_ON"),
            MakeVariant(5, "FOG_EXP2", "STEREO_INSTANCING_ON"),
            MakeVariant(6, "SOFTPARTICLES_ON", "STEREO_INSTANCING_ON"),
        ];

        var picked0 = UnityShaderVariantSelector.PickVariants(pass0, passIndex: 0);
        var byTag0 = picked0.ToDictionary(x => x.Tag, x => x.SubProgram.Element.GetProperty("m_BlobIndex").GetInt32());
        Assert.Equal(1, byTag0["base"]);
        Assert.Equal(3, byTag0["feat_SOFTPARTICLES_ON"]);
        Assert.Equal(2, byTag0["kw_FOG_EXP2"]);
        Assert.Equal(4, byTag0["kw_STEREO_INSTANCING_ON"]);
        Assert.Equal(6, byTag0["kw_SOFTPARTICLES_ON__STEREO_INSTANCING_ON"]);

        List<ResolvedShaderSubProgram> pass1 =
        [
            MakeVariant(10, "POINT"),
            MakeVariant(11, "POINT", "STEREO_INSTANCING_ON"),
        ];
        var picked1 = UnityShaderVariantSelector.PickVariants(pass1, passIndex: 1);
        var byTag1 = picked1.ToDictionary(x => x.Tag, x => x.SubProgram.Element.GetProperty("m_BlobIndex").GetInt32());
        Assert.Equal(10, byTag1["base"]);
        Assert.Equal(11, byTag1["kw_STEREO_INSTANCING_ON"]);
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
}
