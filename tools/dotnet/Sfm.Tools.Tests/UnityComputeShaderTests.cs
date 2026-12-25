using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Commands.Unity;
using Sfm.Tools.Services.Unity.Index;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Shaders;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityComputeShaderTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-compute-tests-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void ComputeAssetParserHandlesAllFiveYamlQuirks()
    {
        const string yaml = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!72 &7200000
            ComputeShader:
              m_Name: Lut3DBakerTest
              variants:
              - serializedVersion: 2
                targetRenderer: 2
                targetLevel: 0
                kernels:
                - serializedVersion: 3
                  name: KBasic
                  uniqueVariants:
                  - serializedVersion: 2
                    cbVariantIndices: 00000000
                    cbs:
                    - name: Params
                      bindPoint: 0
                      samplerBindPoint: -1
                      texDimension: -1
                    textures:
                    - name: _Source
                      bindPoint: 0
                      samplerBindPoint: -1
                      texDimension: 2
                    builtinSamplers:
                    - sampler: 85
                      bindPoint: 0
                    inBuffers:
                    - name: _InBuf
                      bindPoint: 1
                      samplerBindPoint: -1
                      texDimension: -1
                    outBuffers:
                    - name: _OutBuf
                      bindPoint: 0
                      samplerBindPoint: -1
                      texDimension: -1
                    code: 4458424301020304
                    threadGroupSize: 100000001000000001000000
                    requirements: 16385
                    keywords: []
                  variantIndices:
                  - : 0
                  globalKeywords: []
                  localKeywords: []
                  dynamicKeywords: []
                - serializedVersion: 3
                  name: KCustom
                  uniqueVariants:
                  - serializedVersion: 2
                    cbVariantIndices: 01000000
                    cbs:
                    - name: Params
                      bindPoint: 0
                      samplerBindPoint: -1
                      texDimension: -1
                    textures: []
                    builtinSamplers: []
                    inBuffers: []
                    outBuffers:
                    - name: _Output3D
                      bindPoint: 0
                      samplerBindPoint: -1
                      texDimension: 3
                    code: 44584243090a0b0c
                    threadGroupSize: 040000000400000004000000
                    requirements: 16385
                    keywords: []
                  variantIndices:
                  - : 0
                  globalKeywords: []
                  localKeywords: []
                  dynamicKeywords: []
                constantBuffers:
                - name: Params
                  byteSize: 16
                  params:
                  - name: _Size
                    type: 0
                    offset: 0
                    arraySize: 0
                    rowCount: 1
                    colCount: 4
                - name: Params
                  byteSize: 32
                  params:
                  - name: _Size
                    type: 0
                    offset: 0
                    arraySize: 0
                    rowCount: 1
                    colCount: 4
                  - name: _CustomCurve
                    type: 0
                    offset: 16
                    arraySize: 0
                    rowCount: 1
                    colCount: 4
            """;

        var parsed = UnityComputeAssetParser.ParseYaml(yaml, "Fallback");
        Assert.Equal("Lut3DBakerTest", parsed.Name);
        Assert.Equal(2, parsed.Kernels.Count);
        Assert.Equal(2, parsed.DxbcVariants.Count);
        Assert.Equal(64, parsed.SourceSha256.Length);

        var kBasic = parsed.Kernels[0].Variants[0];
        Assert.Equal([16u, 16u, 1u], kBasic.ThreadGroupSize);
        Assert.Single(kBasic.Params.BuiltinSamplers);
        Assert.Equal("sampler_LinearClamp", kBasic.Params.BuiltinSamplers[0].Name);
        Assert.Equal(-1, kBasic.Params.InBuffers[0].TexDimension);
        Assert.Equal(-1, kBasic.Params.OutBuffers[0].TexDimension);
        Assert.Single(kBasic.Params.ConstantBuffers);
        Assert.Equal(16, kBasic.Params.ConstantBuffers[0].Size);
        Assert.Single(kBasic.Params.ConstantBuffers[0].Fields);

        // Digit-only hex threadGroupSize & cbVariantIndices=01000000 selects the 2nd Params CB (32 bytes, 2 fields)
        var kCustom = parsed.Kernels[1].Variants[0];
        Assert.Equal([4u, 4u, 4u], kCustom.ThreadGroupSize);
        Assert.Equal(3, kCustom.Params.OutBuffers[0].TexDimension);
        Assert.Single(kCustom.Params.ConstantBuffers);
        Assert.Equal(32, kCustom.Params.ConstantBuffers[0].Size);
        Assert.Equal(2, kCustom.Params.ConstantBuffers[0].Fields.Count);
        Assert.Equal("_CustomCurve", kCustom.Params.ConstantBuffers[0].Fields[1].Name);
        Assert.Equal(new byte[] { 0x44, 0x58, 0x42, 0x43, 0x09, 0x0a, 0x0b, 0x0c }, parsed.DxbcVariants[1].Dxbc);
    }

    [Fact]
    public async Task ComputeIndexExtractOverlayMigrateAndRebindResourcesWorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Path.Combine(_temp, "data");
        var exported = Path.Combine(dataDir, "unity-project", "ExportedProject");
        var computeDir = Path.Combine(exported, "Assets", "Resources", "FX");
        Directory.CreateDirectory(computeDir);

        const string oldGuid = "1234567890abcdef1234567890abcdef";
        var assetPath = Path.Combine(computeDir, "CustomBlur.asset");
        const string computeYaml = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!72 &7200000
            ComputeShader:
              m_Name: CustomBlur
              variants:
              - serializedVersion: 2
                targetRenderer: 2
                kernels:
                - serializedVersion: 3
                  name: KBlur
                  uniqueVariants:
                  - serializedVersion: 2
                    cbVariantIndices:
                    cbs: []
                    textures: []
                    builtinSamplers: []
                    inBuffers: []
                    outBuffers:
                    - name: _Result
                      bindPoint: 0
                      samplerBindPoint: -1
                      texDimension: 2
                    code: 44584243aa55aa55
                    threadGroupSize: 080000000800000001000000
                    requirements: 16385
                    keywords: []
                  variantIndices:
                  - : 0
                  globalKeywords: []
                  localKeywords: []
                  dynamicKeywords: []
                constantBuffers: []
            """;

        File.WriteAllText(assetPath, computeYaml);
        File.WriteAllText(assetPath + ".meta", $"fileFormatVersion: 2\nguid: {oldGuid}\n");

        // 1. Index builds compute_shaders table and suppresses raw hex bloat in components.yaml_body.
        var dbPath = Path.Combine(dataDir, "unity-assets.sqlite");
        var indexSvc = new UnityAssetIndexService(NullLogger<UnityAssetIndexService>.Instance);
        var idxSummary = indexSvc.Build(dataDir, dbPath);
        Assert.Equal(1, idxSummary.ComputeShaders);

        using (var con = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT yaml_body FROM components WHERE class_id = 72";
            Assert.Equal(DBNull.Value, cmd.ExecuteScalar());
        }

        // 2. Extract compute shader with --no-decompile.
        var extractOut = Path.Combine(_temp, "extracted-computes");
        var extractSvc = new UnityComputeExtractService(
            new RepoConfigService(new RepoManager()),
            new SerializationService(NullLogger<SerializationService>.Instance),
            new UnityShaderDecompilerRunner(),
            new UnityShaderHlslAnnotator(),
            NullLogger<UnityComputeExtractService>.Instance);
        var extracted = await extractSvc.ExtractAsync(new UnityComputeExtractOptions(
            UnityDbPath: dbPath,
            ExportedProjectDir: exported,
            OutDir: extractOut,
            ExactNames: ["CustomBlur"],
            NamePrefixes: [],
            Guids: [],
            DecompilerPath: null,
            NoDecompile: true), ct);
        Assert.Equal(1, extracted.ComputesExtracted);
        Assert.Equal(1, extracted.DxbcExtracted);
        Assert.True(File.Exists(Path.Combine(extractOut, "CustomBlur", "meta.json")));
        Assert.True(File.Exists(Path.Combine(extractOut, "CustomBlur", "k0_KBlur_base.dxbc")));

        // 4. Overlay into Unity project & rebind Resources/FX/CustomBlur.asset -> CustomBlur.compute (type: 2 -> type: 3).
        var store = new UnityComputeOverrideStore();
        var computesOverridesDir = Path.Combine(_temp, "reconstructed-shaders", "computes");
        Directory.CreateDirectory(computesOverridesDir);
        var computeGuid = UnityComputeOverrideStore.DeriveComputeGuid(oldGuid);
        File.WriteAllText(Path.Combine(computesOverridesDir, "CustomBlur.compute"), "#pragma kernel KBlur\n");
        store.WriteSidecar(
            Path.Combine(computesOverridesDir, "CustomBlur.json"),
            new ReconstructedComputeSidecar(
                ComputeName: "CustomBlur",
                Slug: "CustomBlur",
                Guid: oldGuid,
                AssetPath: "Assets/Resources/FX/CustomBlur.asset",
                ComputeGuid: computeGuid,
                SourceSha256: extracted.Computes[0].SourceSha256));

        var projectDir = Path.Combine(_temp, "proj");
        var projResFx = Path.Combine(projectDir, "Assets", "Resources", "FX");
        Directory.CreateDirectory(projResFx);
        File.WriteAllText(Path.Combine(projResFx, "CustomBlur.asset"), computeYaml);
        File.WriteAllText(Path.Combine(projResFx, "CustomBlur.asset.meta"), $"fileFormatVersion: 2\nguid: {oldGuid}\n");
        var refAsset = Path.Combine(projectDir, "Assets", "Holder.asset");
        File.WriteAllText(refAsset, $$"""
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              m_BlurCompute: {fileID: 7200000, guid: {{oldGuid}}, type: 2}
            """);

        var scanBefore = store.ScanProjectComputes(projectDir, computesOverridesDir);
        Assert.Single(scanBefore.DummyComputes);
        Assert.Equal("CustomBlur", scanBefore.DummyComputes[0].ComputeName);

        var overlay = store.OverlayIntoProject(projectDir, computesOverridesDir, dbPath, exported, dryRun: false);
        Assert.Equal(1, overlay.OverlaidCount);
        Assert.True(File.Exists(Path.Combine(projResFx, "CustomBlur.compute")));
        Assert.Contains($"guid: {computeGuid}", File.ReadAllText(Path.Combine(projResFx, "CustomBlur.compute.meta")));

        var rebindSvc = new UnityRebindService(
            new UnityProjectFiles(),
            new UnityScriptIndexer(NullLogger<UnityScriptIndexer>.Instance),
            new UnityAssetIndexer(),
            new UnitySpriteRemapService(),
            NullLogger<UnityRebindService>.Instance);
        var rebind = rebindSvc.Rebind(new UnityRebindOptions(
            ProjectDir: projectDir,
            DllMetaPaths: [],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: [],
            UnityDataDir: null,
            RemapShaders: false,
            DummyShaderDirs: [],
            RemapComputes: true,
            DummyComputeDirs: [],
            DryRun: false));

        Assert.Equal(1, rebind.ComputesRemapped);
        Assert.Equal(1, rebind.DummyFilesRemoved);
        Assert.False(File.Exists(Path.Combine(projResFx, "CustomBlur.asset")));
        Assert.Contains($"guid: {computeGuid}, type: 3", File.ReadAllText(refAsset));

        // 5. Migrate computes: unchanged stays valid, stale gets stashed to stale-computes/.
        var migrateSvc = new UnityComputeMigrateService(
            new RepoConfigService(new RepoManager()),
            store,
            NullLogger<UnityComputeMigrateService>.Instance);
        var migValid = migrateSvc.Migrate(new UnityComputeMigrateOptions(computesOverridesDir, dbPath, exported, DryRun: false, RepoRootOrStartPath: null));
        Assert.Equal(["CustomBlur"], migValid.KeptUnchanged);
        Assert.Empty(migValid.StashedStale);

        store.WriteSidecar(
            Path.Combine(computesOverridesDir, "CustomBlur.json"),
            new ReconstructedComputeSidecar("CustomBlur", "CustomBlur", oldGuid, "Assets/Resources/FX/CustomBlur.asset", computeGuid, "stale-hash"));
        var migStale = migrateSvc.Migrate(new UnityComputeMigrateOptions(computesOverridesDir, dbPath, exported, DryRun: false, RepoRootOrStartPath: null));
        Assert.Equal(["CustomBlur"], migStale.StashedStale);
        Assert.True(File.Exists(Path.Combine(migStale.StaleDir, "CustomBlur.compute")));
    }
}
