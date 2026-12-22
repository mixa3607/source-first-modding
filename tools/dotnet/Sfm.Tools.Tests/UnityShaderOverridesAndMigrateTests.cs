using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Commands.Unity;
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

    private static string CreateShaderDb(
        string primaryRoot,
        IEnumerable<(string Name, string JsonPath, string AssetPath, string Guid, string BlobJson)> rows)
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

        foreach (var (name, jsonPath, assetPath, guid, blobJson) in rows)
        {
            var fullJson = Path.Combine(primaryRoot, jsonPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullJson)!);
            File.WriteAllText(fullJson, $$"""
                {
                  "m_ParsedForm": { "m_Name": "{{name}}", "m_SubShaders": [] },
                  "m_Platforms": [4],
                  "m_Offsets": [[0]],
                  "m_CompressedLengths": [[3]],
                  "m_DecompressedLengths": [[3]],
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
            shaderCmd.CommandText = "INSERT INTO shaders (name, json_path, fallback_name, subshader_count, keywords_json, properties_json, dependencies_json) VALUES ($n, $j, '', 1, '[]', '[]', '[]')";
            shaderCmd.Parameters.AddWithValue("$n", name);
            shaderCmd.Parameters.AddWithValue("$j", jsonPath);
            shaderCmd.ExecuteNonQuery();
        }

        return dbPath;
    }
}
