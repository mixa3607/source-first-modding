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
        Assert.Contains("      00000000:", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("      0000000a:", fixedPopulated, StringComparison.Ordinal);
        Assert.Contains("      000000c6:", fixedPopulated, StringComparison.Ordinal);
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
}
