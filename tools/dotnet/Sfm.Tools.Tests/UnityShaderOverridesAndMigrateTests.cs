using System.Text.Json;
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

public sealed class UnityShaderOverridesAndMigrateTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-shader-ov-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Fact]
    public void ComputeSourceSha256_IgnoresVolatilePptrsAndDetectsContentChanges()
    {
        const string jsonBase = """
            {
              "m_Dependencies": [{ "m_PathID": 1001 }],
              "m_DefaultTextures": { "_MainTex": { "m_PathID": 2002 } },
              "m_ParsedForm": { "m_Name": "Custom/Test", "m_SubShaders": [] },
              "m_Platforms": [4],
              "m_Offsets": [[0]],
              "m_CompressedLengths": [[4]],
              "m_DecompressedLengths": [[4]],
              "m_CompressedBlob": [1, 2, 3, 4],
              "m_StageCounts": [2]
            }
            """;
        const string jsonVolatileOnly = """
            {
              "m_Dependencies": [{ "m_PathID": 9999 }],
              "m_DefaultTextures": { "_MainTex": { "m_PathID": 8888 } },
              "m_ParsedForm": { "m_Name": "Custom/Test", "m_SubShaders": [] },
              "m_Platforms": [4],
              "m_Offsets": [[0]],
              "m_CompressedLengths": [[4]],
              "m_DecompressedLengths": [[4]],
              "m_CompressedBlob": [1, 2, 3, 4],
              "m_StageCounts": [2]
            }
            """;
        const string jsonBlobChanged = """
            {
              "m_Dependencies": [{ "m_PathID": 1001 }],
              "m_ParsedForm": { "m_Name": "Custom/Test", "m_SubShaders": [] },
              "m_Platforms": [4],
              "m_Offsets": [[0]],
              "m_CompressedLengths": [[4]],
              "m_DecompressedLengths": [[4]],
              "m_CompressedBlob": [1, 2, 3, 9],
              "m_StageCounts": [2]
            }
            """;

        using var d1 = JsonDocument.Parse(jsonBase);
        using var d2 = JsonDocument.Parse(jsonVolatileOnly);
        using var d3 = JsonDocument.Parse(jsonBlobChanged);

        var h1 = UnityShaderHash.ComputeSourceSha256(d1.RootElement);
        var h2 = UnityShaderHash.ComputeSourceSha256(d2.RootElement);
        var h3 = UnityShaderHash.ComputeSourceSha256(d3.RootElement);

        Assert.Equal(64, h1.Length);
        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, h3);
    }

    [Fact]
    public void OverlayIntoProject_MatchesByGuidPreservesMetaRejectsStaleAndReportsRemainingDummies()
    {
        var store = new UnityShaderOverrideStore();
        var primaryRoot = Path.Combine(_temp, "unity-assets");
        var dbPath = CreateShaderDb(primaryRoot, [
            ("Custom/One", "primary-content/Assets/Shader/Custom_One.json", "Assets/Shader/Moved_One.shader", "11111111111111111111111111111111", "[1,2,3]"),
            ("Custom/Two", "primary-content/Assets/Shader/Custom_Two.json", "Assets/Shader/Custom_Two.shader", "22222222222222222222222222222222", "[4,5,6]"),
        ]);

        var shaOne = UnityShaderHash.ComputeSourceSha256FromFile(Path.Combine(primaryRoot, "primary-content/Assets/Shader/Custom_One.json"));
        var overridesDir = Path.Combine(_temp, "reconstructed-shaders", "overrides");
        Directory.CreateDirectory(overridesDir);

        File.WriteAllText(Path.Combine(overridesDir, "Custom__One.shader"), "Shader \"Custom/One\" { SubShader { Pass {} } }\n");
        store.WriteSidecar(
            Path.Combine(overridesDir, "Custom__One.json"),
            new ReconstructedShaderSidecar("Custom/One", "Custom__One", "11111111111111111111111111111111", "Assets/Shader/Old_One.shader", shaOne));

        var projectDir = Path.Combine(_temp, "unity-proj");
        var shaderOnePath = Path.Combine(projectDir, "Assets", "Shader", "Moved_One.shader");
        var shaderOneMeta = shaderOnePath + ".meta";
        var shaderTwoPath = Path.Combine(projectDir, "Assets", "Shader", "Custom_Two.shader");
        var shaderTwoMeta = shaderTwoPath + ".meta";
        Directory.CreateDirectory(Path.GetDirectoryName(shaderOnePath)!);

        File.WriteAllText(shaderOnePath, "Shader \"Custom/One\" { // DummyShader }\n");
        File.WriteAllText(shaderOneMeta, "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\n");
        File.WriteAllText(shaderTwoPath, "Shader \"Custom/Two\" { // DummyShader }\n");
        File.WriteAllText(shaderTwoMeta, "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\n");

        var result = store.OverlayIntoProject(projectDir, overridesDir, dbPath, primaryRoot, dryRun: false);
        Assert.Equal(1, result.OverlaidCount);
        Assert.Equal(["Assets/Shader/Moved_One.shader"], result.OverlaidAssetPaths);
        Assert.Empty(result.UnmatchedOverrides);
        Assert.Contains("SubShader { Pass {} }", File.ReadAllText(shaderOnePath), StringComparison.Ordinal);
        Assert.Contains("guid: 11111111111111111111111111111111", File.ReadAllText(shaderOneMeta), StringComparison.Ordinal);

        var remaining = store.FindRemainingDummyShaders(projectDir);
        Assert.Single(remaining);
        Assert.Equal("Custom/Two", remaining[0].ShaderName);
        Assert.Equal("22222222222222222222222222222222", remaining[0].Guid);

        // Corrupt the stored sourceSha256 and confirm overlay fails fast instead of silently writing stale code.
        store.WriteSidecar(
            Path.Combine(overridesDir, "Custom__One.json"),
            new ReconstructedShaderSidecar("Custom/One", "Custom__One", "11111111111111111111111111111111", "Assets/Shader/Moved_One.shader", "deadbeef"));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            store.OverlayIntoProject(projectDir, overridesDir, dbPath, primaryRoot, dryRun: false));
        Assert.Contains("migrate-shaders", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MigrateShaders_KeepsUnchangedUpdatesBindingsStashesChangedAndDeletedAndHonorsDryRun()
    {
        var store = new UnityShaderOverrideStore();
        var primaryRoot = Path.Combine(_temp, "v2-assets");
        var dbPath = CreateShaderDb(primaryRoot, [
            ("Custom/Unchanged", "primary-content/Assets/Shader/Unchanged.json", "Assets/Shader/Unchanged.shader", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "[1,1,1]"),
            ("Custom/Moved", "primary-content/Assets/Shader/Moved_New.json", "Assets/Shader/Moved_New.shader", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "[2,2,2]"),
            ("Custom/Changed", "primary-content/Assets/Shader/Changed.json", "Assets/Shader/Changed.shader", "cccccccccccccccccccccccccccccccc", "[9,9,9]"),
        ]);

        var shaUnchanged = UnityShaderHash.ComputeSourceSha256FromFile(Path.Combine(primaryRoot, "primary-content/Assets/Shader/Unchanged.json"));
        var shaMoved = UnityShaderHash.ComputeSourceSha256FromFile(Path.Combine(primaryRoot, "primary-content/Assets/Shader/Moved_New.json"));

        var overridesDir = Path.Combine(_temp, "shaders", "overrides");
        Directory.CreateDirectory(overridesDir);

        void Seed(string slug, ReconstructedShaderSidecar sidecar)
        {
            File.WriteAllText(Path.Combine(overridesDir, $"{slug}.shader"), $"Shader \"{sidecar.ShaderName}\" {{}}\n");
            store.WriteSidecar(Path.Combine(overridesDir, $"{slug}.json"), sidecar);
        }

        Seed("Custom__Unchanged", new ReconstructedShaderSidecar("Custom/Unchanged", "Custom__Unchanged", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Assets/Shader/Unchanged.shader", shaUnchanged));
        Seed("Custom__Moved", new ReconstructedShaderSidecar("Custom/Moved", "Custom__Moved", "00000000000000000000000000000000", "Assets/Shader/Moved_Old.shader", shaMoved));
        Seed("Custom__Changed", new ReconstructedShaderSidecar("Custom/Changed", "Custom__Changed", "cccccccccccccccccccccccccccccccc", "Assets/Shader/Changed.shader", "old-hash"));
        Seed("Custom__Deleted", new ReconstructedShaderSidecar("Custom/Deleted", "Custom__Deleted", "dddddddddddddddddddddddddddddddd", "Assets/Shader/Deleted.shader", "any-hash"));

        var svc = new UnityShaderMigrateService(
            new RepoConfigService(new RepoManager()),
            store,
            NullLogger<UnityShaderMigrateService>.Instance);

        var dry = svc.Migrate(new UnityShaderMigrateOptions(overridesDir, dbPath, primaryRoot, DryRun: true, RepoRootOrStartPath: null));
        Assert.Equal(4, dry.TotalChecked);
        Assert.Equal(["Custom/Moved", "Custom/Unchanged"], dry.KeptUnchanged);
        Assert.Equal(["Custom/Moved"], dry.UpdatedBindings);
        Assert.Equal(["Custom/Changed"], dry.StashedStale);
        Assert.Equal(["Custom/Deleted"], dry.DeletedUpstream);
        Assert.True(File.Exists(Path.Combine(overridesDir, "Custom__Changed.shader")));
        Assert.False(Directory.Exists(dry.StaleDir));

        var applied = svc.Migrate(new UnityShaderMigrateOptions(overridesDir, dbPath, primaryRoot, DryRun: false, RepoRootOrStartPath: null));
        Assert.Equal(["Custom/Moved", "Custom/Unchanged"], applied.KeptUnchanged);
        Assert.False(File.Exists(Path.Combine(overridesDir, "Custom__Changed.shader")));
        Assert.False(File.Exists(Path.Combine(overridesDir, "Custom__Changed.json")));
        Assert.False(File.Exists(Path.Combine(overridesDir, "Custom__Deleted.shader")));
        Assert.True(File.Exists(Path.Combine(applied.StaleDir, "Custom__Changed.shader")));
        Assert.True(File.Exists(Path.Combine(applied.StaleDir, "Custom__Changed.json")));
        Assert.True(File.Exists(Path.Combine(applied.StaleDir, "Custom__Deleted.shader")));

        var movedSidecar = store.ReadSidecar(Path.Combine(overridesDir, "Custom__Moved.json"));
        Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", movedSidecar.Guid);
        Assert.Equal("Assets/Shader/Moved_New.shader", movedSidecar.AssetPath);
    }

    [Fact]
    public void RebindDeduplicatesDummyShaderCopyAgainstReconstructedShaderInSameDir()
    {
        var projectDir = Path.Combine(_temp, "dedup-project");
        var shaderDir = Path.Combine(projectDir, "Assets", "Shader");
        var matDir = Path.Combine(projectDir, "Assets", "Material");
        Directory.CreateDirectory(shaderDir);
        Directory.CreateDirectory(matDir);

        var canonicalGuid = "11111111111111111111111111111111";
        var dupGuid = "22222222222222222222222222222222";
        var canonicalShader = Path.Combine(shaderDir, "AE_Leaves.shader");
        var dupShader = Path.Combine(shaderDir, "AE_Leaves_0.shader");
        var matPath = Path.Combine(matDir, "Leaf.mat");

        File.WriteAllText(canonicalShader, "Shader \"AE/Leaves\" { SubShader { Pass {} } }\n");
        File.WriteAllText(canonicalShader + ".meta", $"fileFormatVersion: 2\nguid: {canonicalGuid}\n");
        File.WriteAllText(dupShader, "Shader \"AE/Leaves\" { //DummyShader\n SubShader { Pass {} } }\n");
        File.WriteAllText(dupShader + ".meta", $"fileFormatVersion: 2\nguid: {dupGuid}\n");
        File.WriteAllText(matPath, $"%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  m_Shader: {{fileID: 4800000, guid: {dupGuid}, type: 3}}\n");

        var rebind = new UnityRebindService(
            new UnityProjectFiles(),
            new UnityScriptIndexer(NullLogger<UnityScriptIndexer>.Instance),
            new UnityAssetIndexer(),
            new UnitySpriteRemapService(),
            NullLogger<UnityRebindService>.Instance);

        var result = rebind.Rebind(new UnityRebindOptions(
            ProjectDir: projectDir,
            DllMetaPaths: [],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: [],
            UnityDataDir: null,
            RemapShaders: true,
            DummyShaderDirs: [shaderDir],
            RemapComputes: false,
            DummyComputeDirs: [],
            DryRun: false));

        Assert.Equal(1, result.ShadersRemapped);
        Assert.Equal(1, result.DummyFilesRemoved);
        Assert.True(File.Exists(canonicalShader));
        Assert.False(File.Exists(dupShader));
        Assert.False(File.Exists(dupShader + ".meta"));
        Assert.Contains(canonicalGuid, File.ReadAllText(matPath));
        Assert.DoesNotContain(dupGuid, File.ReadAllText(matPath));
    }

    [Fact]
    public async Task DuplicateShaderLabNames_CorrelateFlippedSuffixesDisambiguateSlugsOverlayMigrateAndGuardRebind()
    {
        var ct = TestContext.Current.CancellationToken;
        var primaryRoot = Path.Combine(_temp, "dup-assets");
        var exportedProject = Path.Combine(primaryRoot, "unity-project", "ExportedProject");
        var exportedShaderDir = Path.Combine(exportedProject, "Assets", "Shader");
        Directory.CreateDirectory(exportedShaderDir);

        const string guidA = "24e29583111111111111111111111111"; // 11-prop Fresnel shader -> ExportedProject Custom_Dup.shader
        const string guidB = "6f94c57d222222222222222222222222"; // 4-prop Metallic shader -> ExportedProject Custom_Dup_0.shader

        // Flipped _0 assignment vs primary-content JSONs when two distinct shaders share the same ShaderLab name:
        // ExportedProject/Custom_Dup.shader (guidA) has {_Fresnel, _EdgeColor}
        // ExportedProject/Custom_Dup_0.shader (guidB) has {_Metallic, _Glossiness}
        File.WriteAllText(
            Path.Combine(exportedShaderDir, "Custom_Dup.shader"),
            """
            Shader "Custom/Dup" {
                Properties {
                    _Fresnel ("Fresnel", Float) = 1
                    [HDR] _EdgeColor ("Edge", Color) = (1,1,1,1)
                }
                // DummyShader
            }
            """);
        File.WriteAllText(Path.Combine(exportedShaderDir, "Custom_Dup.shader.meta"), $"fileFormatVersion: 2\nguid: {guidA}\n");

        File.WriteAllText(
            Path.Combine(exportedShaderDir, "Custom_Dup_0.shader"),
            """
            Shader "Custom/Dup" {
                Properties {
                    _Metallic ("Metallic", Float) = 0
                    _Glossiness ("Smoothness", Range(0,1)) = 0.5
                }
                // DummyShader
            }
            """);
        File.WriteAllText(Path.Combine(exportedShaderDir, "Custom_Dup_0.shader.meta"), $"fileFormatVersion: 2\nguid: {guidB}\n");

        // In primary-content, Custom_Dup.json has {_Metallic, _Glossiness} (matches guidB!)
        // and Custom_Dup_0.json has {_Fresnel, _EdgeColor} (matches guidA!).
        var dbPath = CreateShaderDbWithProps(primaryRoot, [
            (
                "Custom/Dup",
                "primary-content/Assets/Shader/Custom_Dup.json",
                "Assets/Shader/Custom_Dup.shader",
                guidA,
                "\"AQID\"",
                """[{"m_Name":"_Metallic","m_Description":"Metallic","m_Type":2,"m_Flags":0,"m_DefValue_0_":0,"m_DefValue_1_":0,"m_DefValue_2_":0,"m_DefValue_3_":0},{"m_Name":"_Glossiness","m_Description":"Smoothness","m_Type":3,"m_Flags":0,"m_DefValue_0_":0.5,"m_DefValue_1_":0,"m_DefValue_2_":1,"m_DefValue_3_":0}]"""),
            (
                "Custom/Dup",
                "primary-content/Assets/Shader/Custom_Dup_0.json",
                "Assets/Shader/Custom_Dup_0.shader",
                guidB,
                "\"BAUG\"",
                """[{"m_Name":"_Fresnel","m_Description":"Fresnel","m_Type":2,"m_Flags":0,"m_DefValue_0_":1,"m_DefValue_1_":0,"m_DefValue_2_":0,"m_DefValue_3_":0},{"m_Name":"_EdgeColor","m_Description":"Edge","m_Type":0,"m_Flags":16,"m_DefValue_0_":1,"m_DefValue_1_":1,"m_DefValue_2_":1,"m_DefValue_3_":1}]"""),
        ]);

        // 1. Verify UnityShaderIndexRepository returns BOTH rows with flipped suffixes accurately correlated.
        var records = UnityShaderIndexRepository.QueryShaderRecords(dbPath, primaryRoot);
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.True(r.IsDuplicateName));

        var recMetallic = Assert.Single(records, r => r.JsonPath.EndsWith("Custom_Dup.json", StringComparison.Ordinal));
        var recFresnel = Assert.Single(records, r => r.JsonPath.EndsWith("Custom_Dup_0.json", StringComparison.Ordinal));
        Assert.Equal(guidB, recMetallic.Guid);
        Assert.Equal("Assets/Shader/Custom_Dup_0.shader", recMetallic.AssetPath);
        Assert.Equal(guidA, recFresnel.Guid);
        Assert.Equal("Assets/Shader/Custom_Dup.shader", recFresnel.AssetPath);

        // 2. Verify UnityShaderExtractService emits disambiguated slugs and supports --guid filtering.
        var extractOut = Path.Combine(_temp, "dup-extracted");
        var extractSvc = new UnityShaderExtractService(
            new RepoConfigService(new RepoManager()),
            new SerializationService(NullLogger<SerializationService>.Instance),
            new UnityShaderDumpParser(),
            new UnityShaderDecompilerRunner(),
            new UnityShaderHlslAnnotator(),
            NullLogger<UnityShaderExtractService>.Instance);

        var extractAll = await extractSvc.ExtractAsync(new UnityShaderExtractOptions(
            UnityDbPath: dbPath,
            PrimaryRoot: primaryRoot,
            OutDir: extractOut,
            NamePrefixes: [],
            DecompilerPath: null,
            ExactNames: ["Custom/Dup"],
            NoDecompile: true), ct);

        Assert.Equal(2, extractAll.ShadersExtracted);
        Assert.Contains(extractAll.Shaders, s => s.Slug == "Custom__Dup__24e29583" && s.Guid == guidA);
        Assert.Contains(extractAll.Shaders, s => s.Slug == "Custom__Dup__6f94c57d" && s.Guid == guidB);

        var extractOne = await extractSvc.ExtractAsync(new UnityShaderExtractOptions(
            UnityDbPath: dbPath,
            PrimaryRoot: primaryRoot,
            OutDir: Path.Combine(_temp, "dup-extracted-one"),
            NamePrefixes: [],
            DecompilerPath: null,
            Guids: [guidA],
            NoDecompile: true), ct);
        Assert.Single(extractOne.Shaders);
        Assert.Equal("Custom__Dup__24e29583", extractOne.Shaders[0].Slug);

        // 3. Verify InspectOverrides, OverlayIntoProject (including ambiguous name-only guard), and Migrate.
        var store = new UnityShaderOverrideStore();
        var shaMetallic = UnityShaderHash.ComputeSourceSha256FromFile(Path.Combine(primaryRoot, "primary-content/Assets/Shader/Custom_Dup.json"));
        var shaFresnel = UnityShaderHash.ComputeSourceSha256FromFile(Path.Combine(primaryRoot, "primary-content/Assets/Shader/Custom_Dup_0.json"));
        var overridesDir = Path.Combine(_temp, "dup-overrides", "overrides");
        Directory.CreateDirectory(overridesDir);

        File.WriteAllText(Path.Combine(overridesDir, "Custom__Dup__24e29583.shader"), "Shader \"Custom/Dup\" { Properties { _Fresnel (\"F\", Float) = 1 _EdgeColor (\"E\", Color) = (1,1,1,1) } SubShader { Pass {} } }\n");
        store.WriteSidecar(
            Path.Combine(overridesDir, "Custom__Dup__24e29583.json"),
            new ReconstructedShaderSidecar("Custom/Dup", "Custom__Dup__24e29583", "00000000000000000000000000000000", "Assets/Shader/Old_A.shader", shaFresnel));

        File.WriteAllText(Path.Combine(overridesDir, "Custom__Dup__6f94c57d.shader"), "Shader \"Custom/Dup\" { Properties { _Metallic (\"M\", Float) = 0 _Glossiness (\"G\", Float) = 0.5 } SubShader { Pass {} } }\n");
        store.WriteSidecar(
            Path.Combine(overridesDir, "Custom__Dup__6f94c57d.json"),
            new ReconstructedShaderSidecar("Custom/Dup", "Custom__Dup__6f94c57d", guidB, "Assets/Shader/Custom_Dup_0.shader", shaMetallic));

        // Migrate must match shaFresnel -> guidA and update its stale GUID/AssetPath using disambiguated Slug IDs.
        var migrateSvc = new UnityShaderMigrateService(
            new RepoConfigService(new RepoManager()),
            store,
            NullLogger<UnityShaderMigrateService>.Instance);
        var mig = migrateSvc.Migrate(new UnityShaderMigrateOptions(overridesDir, dbPath, primaryRoot, DryRun: false, RepoRootOrStartPath: null));
        Assert.Equal(2, mig.TotalChecked);
        Assert.Contains("Custom__Dup__24e29583", mig.UpdatedBindings);
        Assert.Empty(mig.StashedStale);

        var updatedSidecarA = store.ReadSidecar(Path.Combine(overridesDir, "Custom__Dup__24e29583.json"));
        Assert.Equal(guidA, updatedSidecarA.Guid);
        Assert.Equal("Assets/Shader/Custom_Dup.shader", updatedSidecarA.AssetPath);

        // Overlay both overrides into a project with both shaders.
        var projectDir = Path.Combine(_temp, "dup-proj");
        var projShaderDir = Path.Combine(projectDir, "Assets", "Shader");
        Directory.CreateDirectory(projShaderDir);
        File.Copy(Path.Combine(exportedShaderDir, "Custom_Dup.shader"), Path.Combine(projShaderDir, "Custom_Dup.shader"));
        File.Copy(Path.Combine(exportedShaderDir, "Custom_Dup.shader.meta"), Path.Combine(projShaderDir, "Custom_Dup.shader.meta"));
        File.Copy(Path.Combine(exportedShaderDir, "Custom_Dup_0.shader"), Path.Combine(projShaderDir, "Custom_Dup_0.shader"));
        File.Copy(Path.Combine(exportedShaderDir, "Custom_Dup_0.shader.meta"), Path.Combine(projShaderDir, "Custom_Dup_0.shader.meta"));

        var overlay = store.OverlayIntoProject(projectDir, overridesDir, dbPath, primaryRoot, dryRun: false);
        Assert.Equal(2, overlay.OverlaidCount);
        Assert.Contains("_Fresnel", File.ReadAllText(Path.Combine(projShaderDir, "Custom_Dup.shader")));
        Assert.Contains("_Metallic", File.ReadAllText(Path.Combine(projShaderDir, "Custom_Dup_0.shader")));

        // Verify ambiguous name-only fallback is forbidden when GUID and AssetPath do not match and 2 shaders share ShaderName.
        var ambigDir = Path.Combine(_temp, "ambig-ov");
        Directory.CreateDirectory(ambigDir);
        File.WriteAllText(Path.Combine(ambigDir, "Custom__Dup.shader"), "Shader \"Custom/Dup\" {}\n");
        store.WriteSidecar(
            Path.Combine(ambigDir, "Custom__Dup.json"),
            new ReconstructedShaderSidecar("Custom/Dup", "Custom__Dup", null, null, shaFresnel));
        var ambigOverlay = store.OverlayIntoProject(projectDir, ambigDir, unityDbPath: null, primaryRoot: null, dryRun: false);
        Assert.Equal(0, ambigOverlay.OverlaidCount);
        Assert.Single(ambigOverlay.UnmatchedOverrides);

        // 4. Verify BuildDummyShaderGuidMap does NOT remap a dummy shader to a distinct sibling shader with different Properties.
        File.WriteAllText(
            Path.Combine(projShaderDir, "Custom_Dup_0.shader"),
            """
            Shader "Custom/Dup" {
                Properties {
                    _Metallic ("Metallic", Float) = 0
                    _Glossiness ("Smoothness", Range(0,1)) = 0.5
                }
                // DummyShader
            }
            """);
        var indexer = new UnityAssetIndexer();
        var indexed = new Dictionary<string, IndexedShaderTarget>(StringComparer.Ordinal);
        indexer.IndexShaderFile(Path.Combine(projShaderDir, "Custom_Dup.shader"), [projShaderDir], indexed);
        var remapPlan = indexer.BuildDummyShaderGuidMap([projShaderDir], indexed);
        Assert.Empty(remapPlan.GuidMap);
        Assert.Empty(remapPlan.RemappedFiles);
    }

    [Fact]
    public async Task DuplicateShadersInGuid8Subdirs_IndexQueryExtractAndOverlayRoundTripCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Path.Combine(_temp, "guid8-assets");
        var exportedShaderRoot = Path.Combine(dataDir, "unity-project", "ExportedProject", "Assets", "Shader");
        var primaryShaderRoot = Path.Combine(dataDir, "primary-content", "Assets", "Shader");

        const string guidA = "24e29583111111111111111111111111";
        const string guidB = "6f94c57d222222222222222222222222";
        var dirA = guidA[..8];
        var dirB = guidB[..8];

        Directory.CreateDirectory(Path.Combine(exportedShaderRoot, dirA));
        Directory.CreateDirectory(Path.Combine(exportedShaderRoot, dirB));
        Directory.CreateDirectory(Path.Combine(primaryShaderRoot, dirA));
        Directory.CreateDirectory(Path.Combine(primaryShaderRoot, dirB));

        File.WriteAllText(
            Path.Combine(exportedShaderRoot, dirA, "Custom_Hole.shader"),
            "Shader \"Custom/Hole\" { Properties { _Fresnel (\"F\", Float) = 1 } // DummyShader }\n");
        File.WriteAllText(
            Path.Combine(exportedShaderRoot, dirA, "Custom_Hole.shader.meta"),
            $"fileFormatVersion: 2\nguid: {guidA}\n");

        File.WriteAllText(
            Path.Combine(exportedShaderRoot, dirB, "Custom_Hole.shader"),
            "Shader \"Custom/Hole\" { Properties { _Metallic (\"M\", Float) = 0 } // DummyShader }\n");
        File.WriteAllText(
            Path.Combine(exportedShaderRoot, dirB, "Custom_Hole.shader.meta"),
            $"fileFormatVersion: 2\nguid: {guidB}\n");

        File.WriteAllText(Path.Combine(primaryShaderRoot, dirA, "Custom_Hole.json"), """
            {
              "m_ParsedForm": {
                "m_Name": "Custom/Hole",
                "m_PropInfo": { "m_Props": [{ "m_Name": "_Fresnel", "m_Description": "F", "m_Type": 2, "m_Flags": 0, "m_DefValue_0_": 1, "m_DefValue_1_": 0, "m_DefValue_2_": 0, "m_DefValue_3_": 0 }] },
                "m_SubShaders": []
              },
              "m_Platforms": [4],
              "m_Offsets": [[]],
              "m_CompressedLengths": [[]],
              "m_DecompressedLengths": [[]],
              "m_CompressedBlob": "AQID",
              "m_StageCounts": [2]
            }
            """);

        File.WriteAllText(Path.Combine(primaryShaderRoot, dirB, "Custom_Hole.json"), """
            {
              "m_ParsedForm": {
                "m_Name": "Custom/Hole",
                "m_PropInfo": { "m_Props": [{ "m_Name": "_Metallic", "m_Description": "M", "m_Type": 2, "m_Flags": 0, "m_DefValue_0_": 0, "m_DefValue_1_": 0, "m_DefValue_2_": 0, "m_DefValue_3_": 0 }] },
                "m_SubShaders": []
              },
              "m_Platforms": [4],
              "m_Offsets": [[]],
              "m_CompressedLengths": [[]],
              "m_DecompressedLengths": [[]],
              "m_CompressedBlob": "BAUG",
              "m_StageCounts": [2]
            }
            """);

        var indexSvc = new UnityAssetIndexService(NullLogger<UnityAssetIndexService>.Instance);
        var summary = indexSvc.Build(dataDir);
        Assert.Equal(2, summary.Shaders);

        var records = UnityShaderIndexRepository.QueryShaderRecords(summary.OutputPath, dataDir);
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.True(r.IsDuplicateName));
        Assert.Contains(records, r => r.Guid == guidA && r.AssetPath == $"Assets/Shader/{dirA}/Custom_Hole.shader");
        Assert.Contains(records, r => r.Guid == guidB && r.AssetPath == $"Assets/Shader/{dirB}/Custom_Hole.shader");

        var extractSvc = new UnityShaderExtractService(
            new RepoConfigService(new RepoManager()),
            new SerializationService(NullLogger<SerializationService>.Instance),
            new UnityShaderDumpParser(),
            new UnityShaderDecompilerRunner(),
            new UnityShaderHlslAnnotator(),
            NullLogger<UnityShaderExtractService>.Instance);

        var extracted = await extractSvc.ExtractAsync(new UnityShaderExtractOptions(
            UnityDbPath: summary.OutputPath,
            PrimaryRoot: dataDir,
            OutDir: Path.Combine(_temp, "guid8-extract"),
            NamePrefixes: [],
            DecompilerPath: null,
            ExactNames: ["Custom/Hole"],
            NoDecompile: true), ct);

        Assert.Equal(2, extracted.ShadersExtracted);
        Assert.Contains(extracted.Shaders, s => s.Slug == $"Custom__Hole__{dirA}" && s.AssetPath == $"Assets/Shader/{dirA}/Custom_Hole.shader");
        Assert.Contains(extracted.Shaders, s => s.Slug == $"Custom__Hole__{dirB}" && s.AssetPath == $"Assets/Shader/{dirB}/Custom_Hole.shader");

        var store = new UnityShaderOverrideStore();
        var overridesDir = Path.Combine(_temp, "guid8-overrides", "overrides");
        Directory.CreateDirectory(overridesDir);
        foreach (var sh in extracted.Shaders)
        {
            var body = sh.Guid == guidA
                ? "Shader \"Custom/Hole\" { Properties { _Fresnel (\"F\", Float) = 1 } SubShader { Pass {} } }\n"
                : "Shader \"Custom/Hole\" { Properties { _Metallic (\"M\", Float) = 0 } SubShader { Pass {} } }\n";
            File.WriteAllText(Path.Combine(overridesDir, $"{sh.Slug}.shader"), body);
            store.WriteSidecar(
                Path.Combine(overridesDir, $"{sh.Slug}.json"),
                new ReconstructedShaderSidecar(sh.Name, sh.Slug, sh.Guid, sh.AssetPath, sh.SourceSha256));
        }

        var projectDir = Path.Combine(_temp, "guid8-project");
        foreach (var sub in new[] { dirA, dirB })
        {
            var destDir = Path.Combine(projectDir, "Assets", "Shader", sub);
            Directory.CreateDirectory(destDir);
            File.Copy(Path.Combine(exportedShaderRoot, sub, "Custom_Hole.shader"), Path.Combine(destDir, "Custom_Hole.shader"));
            File.Copy(Path.Combine(exportedShaderRoot, sub, "Custom_Hole.shader.meta"), Path.Combine(destDir, "Custom_Hole.shader.meta"));
        }

        var overlay = store.OverlayIntoProject(projectDir, overridesDir, summary.OutputPath, dataDir, dryRun: false);
        Assert.Equal(2, overlay.OverlaidCount);
        Assert.Empty(overlay.UnmatchedOverrides);
        Assert.Contains("_Fresnel", File.ReadAllText(Path.Combine(projectDir, "Assets", "Shader", dirA, "Custom_Hole.shader")));
        Assert.Contains("_Metallic", File.ReadAllText(Path.Combine(projectDir, "Assets", "Shader", dirB, "Custom_Hole.shader")));
    }

    private static string CreateShaderDb(
        string primaryRoot,
        IEnumerable<(string Name, string JsonPath, string AssetPath, string Guid, string BlobJson)> rows) =>
        CreateShaderDbWithProps(
            primaryRoot,
            rows.Select(r => (r.Name, r.JsonPath, r.AssetPath, r.Guid, r.BlobJson, "[]")));

    private static string CreateShaderDbWithProps(
        string primaryRoot,
        IEnumerable<(string Name, string JsonPath, string AssetPath, string Guid, string BlobJson, string PropsJson)> rows)
    {
        Directory.CreateDirectory(primaryRoot);
        var dbPath = Path.Combine(primaryRoot, "unity-assets.sqlite");

        using var con = new SqliteConnection($"Data Source={dbPath}");
        con.Open();
        using (var init = con.CreateCommand())
        {
            init.CommandText = """
                CREATE TABLE assets (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    guid TEXT UNIQUE,
                    asset_path TEXT UNIQUE NOT NULL,
                    name TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    byte_size INTEGER NOT NULL
                );
                CREATE TABLE shaders (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    json_path TEXT NOT NULL,
                    fallback_name TEXT NOT NULL,
                    subshader_count INTEGER NOT NULL,
                    keywords_json TEXT NOT NULL,
                    properties_json TEXT NOT NULL,
                    dependencies_json TEXT NOT NULL
                );
                """;
            init.ExecuteNonQuery();
        }

        foreach (var (name, jsonPath, assetPath, guid, blobJson, propsJson) in rows)
        {
            var fullJson = Path.Combine(primaryRoot, jsonPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullJson)!);
            var isBase64Blob = blobJson.StartsWith('"');
            var offsetsJson = isBase64Blob ? "[[]]" : "[[0]]";
            var lengthsJson = isBase64Blob ? "[[]]" : "[[3]]";
            File.WriteAllText(fullJson, $$"""
                {
                  "m_ParsedForm": {
                    "m_Name": "{{name}}",
                    "m_PropInfo": { "m_Props": {{propsJson}} },
                    "m_SubShaders": []
                  },
                  "m_Platforms": [4],
                  "m_Offsets": {{offsetsJson}},
                  "m_CompressedLengths": {{lengthsJson}},
                  "m_DecompressedLengths": {{lengthsJson}},
                  "m_CompressedBlob": {{blobJson}},
                  "m_StageCounts": [2]
                }
                """);

            using var assetCmd = con.CreateCommand();
            assetCmd.CommandText = "INSERT INTO assets (guid, asset_path, name, kind, byte_size) VALUES ($g, $p, $n, 'shader', 10)";
            assetCmd.Parameters.AddWithValue("$g", guid);
            assetCmd.Parameters.AddWithValue("$p", assetPath);
            assetCmd.Parameters.AddWithValue("$n", Path.GetFileNameWithoutExtension(assetPath));
            assetCmd.ExecuteNonQuery();

            using var shaderCmd = con.CreateCommand();
            shaderCmd.CommandText = "INSERT INTO shaders (name, json_path, fallback_name, subshader_count, keywords_json, properties_json, dependencies_json) VALUES ($n, $j, '', 1, '[]', $props, '[]')";
            shaderCmd.Parameters.AddWithValue("$n", name);
            shaderCmd.Parameters.AddWithValue("$j", jsonPath);
            shaderCmd.Parameters.AddWithValue("$props", propsJson);
            shaderCmd.ExecuteNonQuery();
        }

        return dbPath;
    }
}
