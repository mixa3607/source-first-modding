using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity.Bootstrap;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityBootstrapTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-bootstrap-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Fact]
    public void CompileMatchers_ExcludesSubtreeFilesForDirectoryPatterns()
    {
        var matchers = UnityBootstrapGlob.CompileMatchers(["StreamingAssets/aa", "Cpp2ILInjected/**", "*.csproj"]);
        Assert.True(UnityBootstrapGlob.IsExcluded("StreamingAssets/aa/catalog.json", matchers));
        Assert.True(UnityBootstrapGlob.IsExcluded("Cpp2ILInjected/Cpp2ILHelpers.cs", matchers));
        Assert.True(UnityBootstrapGlob.IsExcluded("Assembly-CSharp.csproj", matchers));
        Assert.False(UnityBootstrapGlob.IsExcluded("StreamingAssets/other.json", matchers));
        Assert.False(UnityBootstrapGlob.IsExcluded("Game/Pool/PoolSO.cs", matchers));
    }

    [Fact]
    public void PatchManifestJson_MergesIdempotentlyAndSkipsRewriteWhenUnchanged()
    {
        var fixes = new UnityProjectFixesService();
        var exportedDir = Path.Combine(_temp, "exported");
        var targetDir = Path.Combine(_temp, "target");
        Directory.CreateDirectory(Path.Combine(exportedDir, "Packages"));
        Directory.CreateDirectory(Path.Combine(targetDir, "Packages"));
        File.WriteAllText(
            Path.Combine(exportedDir, "Packages", "manifest.json"),
            """{"dependencies":{"com.unity.modules.ui":"1.0.0"}}""");

        var packages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["com.unity.addressables"] = "1.19.4",
            ["com.unity.cinemachine"] = "2.7.8",
        };

        var dry = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: true);
        Assert.Equal(2, dry.Updated);
        Assert.False(File.Exists(Path.Combine(targetDir, "Packages", "manifest.json")));

        var applied = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: false);
        Assert.Equal(2, applied.Updated);

        var manifestPath = Path.Combine(targetDir, "Packages", "manifest.json");
        var mtime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(manifestPath, mtime);

        var second = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: false);
        Assert.Equal(0, second.Updated);
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(manifestPath));

        var ensureSprite = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [UnityProjectFixesService.SpritePackageName] = UnityProjectFixesService.SpritePackageVersion,
        };
        var withSprite = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: false, ensureSprite);
        Assert.Equal([UnityProjectFixesService.SpritePackageName], withSprite.AddedMissing);

        // Existing custom version must never be overwritten by ensureIfMissing.
        File.WriteAllText(manifestPath, """{"dependencies":{"com.unity.2d.sprite":"1.0.1","com.unity.modules.ui":"1.0.0"}}""");
        var keepPinned = fixes.PatchManifestJson(targetDir, exportedDir, new Dictionary<string, string>(), dryRun: false, ensureSprite);
        Assert.Equal(0, keepPinned.Updated);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        Assert.Equal("1.0.1", doc.RootElement.GetProperty("dependencies").GetProperty(UnityProjectFixesService.SpritePackageName).GetString());
    }

    [Fact]
    public void UnpackUnityPackage_FiltersByPrefixAndHandlesTrailingSlashDirs()
    {
        var unpacker = new UnityPackageUnpacker(new UnityProjectFixesService(), NullLogger<UnityPackageUnpacker>.Instance);
        var pkgPath = Path.Combine(_temp, "TMP Essential Resources.unitypackage");
        var targetDir = Path.Combine(_temp, "pkg-target");
        Directory.CreateDirectory(targetDir);

        WriteSyntheticUnityPackage(pkgPath, [
            ("aaaa1111/pathname", "Assets/TextMesh Pro/Shaders/\n"),
            ("aaaa1111/asset.meta", "fileFormatVersion: 2\nguid: aaaa1111aaaa1111aaaa1111aaaa1111\n"),
            ("bbbb2222/pathname", "Assets/TextMesh Pro/Shaders/TMP_SDF.shader"),
            ("bbbb2222/asset", "Shader \"TextMeshPro/Distance Field\" {}\n"),
            ("bbbb2222/asset.meta", "fileFormatVersion: 2\nguid: bbbb2222bbbb2222bbbb2222bbbb2222\n"),
            ("cccc3333/pathname", "Assets/TextMesh Pro/Fonts/LiberationSans.ttf"),
            ("cccc3333/asset", "font-bytes"),
            ("cccc3333/asset.meta", "fileFormatVersion: 2\nguid: cccc3333cccc3333cccc3333cccc3333\n"),
        ]);

        var dry = unpacker.UnpackUnityPackage(pkgPath, targetDir, "Assets/TextMesh Pro/Shaders", dryRun: true);
        Assert.Equal(1, dry.FilesWritten);
        Assert.False(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Shaders", "TMP_SDF.shader")));

        var applied = unpacker.UnpackUnityPackage(pkgPath, targetDir, "Assets/TextMesh Pro/Shaders", dryRun: false);
        Assert.Equal(1, applied.FilesWritten);
        Assert.Equal(2, applied.MetasWritten);
        Assert.Equal(1, applied.DirsCreated);
        Assert.Contains("guid: bbbb2222bbbb2222bbbb2222bbbb2222", File.ReadAllText(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Shaders", "TMP_SDF.shader.meta")));
        Assert.False(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Fonts", "LiberationSans.ttf")));
    }

    [Fact]
    public void ScanAndFixAssetTreeAndRgbmPatch_DetectLightmapsSpritesAndFixOggMeta()
    {
        var fixes = new UnityProjectFixesService();
        var root = Path.Combine(_temp, "scan");
        var scenesDir = Path.Combine(root, "Assets", "Scenes", "Level1");
        var audioDir = Path.Combine(root, "Assets", "Audio");
        var texDir = Path.Combine(root, "Assets", "Textures");
        var nestedEditorDir = Path.Combine(root, "Assets", "Plugins", "Editor");
        var settingsDir = Path.Combine(root, "ProjectSettings");
        var settingsPath = Path.Combine(settingsDir, "ProjectSettings.asset");

        Directory.CreateDirectory(scenesDir);
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(texDir);
        Directory.CreateDirectory(nestedEditorDir);
        Directory.CreateDirectory(settingsDir);

        File.WriteAllText(settingsPath, "PlayerSettings:\n  m_BuildTargetGroupLightmapEncodingQuality: []\n");
        var zeroOgg = Path.Combine(audioDir, "Music.ogg.meta");
        File.WriteAllText(zeroOgg, "fileFormatVersion: 2\nAudioImporter:\n  defaultSettings:\n    quality: 0\n");
        File.WriteAllText(Path.Combine(nestedEditorDir, "Gizmo.png.meta"), "TextureImporter:\n  textureType: 8\n");

        var baseline = fixes.ScanAndFixAssetTree(root, dryRun: true);
        Assert.Equal(new AssetTreeScanResult(false, false, 1), baseline);

        File.WriteAllText(Path.Combine(scenesDir, "Lightmap-0.texture2D"), "Texture2D:\n  m_LightmapFormat: 2\n");
        File.WriteAllText(Path.Combine(texDir, "HudIcon.png.meta"), "TextureImporter:\n  textureType: 8\n");

        var applied = fixes.ScanAndFixAssetTree(root, dryRun: false);
        Assert.Equal(new AssetTreeScanResult(true, true, 1), applied);
        Assert.Contains("quality: 0.75", File.ReadAllText(zeroOgg));

        Assert.Equal(new RgbmLightmapPatchResult(true, true), fixes.PatchProjectSettingsForRgbmLightmaps(root, false, applied.RgbmDetected));
        Assert.Contains("- m_BuildTarget: Standalone", File.ReadAllText(settingsPath));
        Assert.Equal(new RgbmLightmapPatchResult(true, false), fixes.PatchProjectSettingsForRgbmLightmaps(root, false, applied.RgbmDetected));
    }

    [Fact]
    public void CaseCollisionPlanner_PreservesCollidingGuidsAndMonoBehaviourNames()
    {
        var planner = new UnityCaseCollisionPlanner();
        var src = Path.Combine(_temp, "cc-src");
        var dest = Path.Combine(_temp, "cc-dest");
        Directory.CreateDirectory(Path.Combine(src, "Mesh"));
        Directory.CreateDirectory(Path.Combine(src, "Scripts"));
        Directory.CreateDirectory(Path.Combine(src, "StreamingAssets", "aa"));

        File.WriteAllText(Path.Combine(src, "Mesh", "Water.asset"), "MESH-UPPER");
        File.WriteAllText(Path.Combine(src, "Mesh", "Water.asset.meta"), "guid: 11111111111111111111111111111111\n");
        File.WriteAllText(Path.Combine(src, "Mesh", "water.asset"), "MESH-LOWER");
        File.WriteAllText(Path.Combine(src, "Mesh", "water.asset.meta"), "guid: 22222222222222222222222222222222\n");

        File.WriteAllText(Path.Combine(src, "Scripts", "Widget.cs"), "public static class WidgetHelper {}");
        File.WriteAllText(Path.Combine(src, "Scripts", "Widget.cs.meta"), "guid: 33333333333333333333333333333333\n");
        File.WriteAllText(Path.Combine(src, "Scripts", "widget.cs"), "using UnityEngine;\npublic class widget : MonoBehaviour {}");
        File.WriteAllText(Path.Combine(src, "Scripts", "widget.cs.meta"), "guid: 44444444444444444444444444444444\n");

        // Collisions inside excluded StreamingAssets/aa must be ignored.
        File.WriteAllText(Path.Combine(src, "StreamingAssets", "aa", "Cat.bin"), "A");
        File.WriteAllText(Path.Combine(src, "StreamingAssets", "aa", "cat.bin"), "B");

        var plan = planner.PlanRemaps(src, UnityBootstrapGlob.CompileMatchers(["StreamingAssets/aa"]));
        Assert.Equal(
            [
                new CaseCollisionRemap("Mesh/water.asset", "Mesh/water__case2.asset", true, false),
                new CaseCollisionRemap("Scripts/Widget.cs", "Scripts/Widget__case2.cs", true, false),
            ],
            plan.Remaps);

        Assert.Equal(2, planner.ApplyRemaps(src, dest, plan.Remaps, dryRun: false));
        Assert.Equal("MESH-LOWER", File.ReadAllText(Path.Combine(dest, "Mesh", "water__case2.asset")));
        Assert.Equal("guid: 22222222222222222222222222222222\n", File.ReadAllText(Path.Combine(dest, "Mesh", "water__case2.asset.meta")));
    }

    [Fact]
    public async Task UnityBootstrapCli_SupportsConfigOverlaysAndDryRunOnFreshTarget()
    {
        var repoRoot = Path.Combine(_temp, "fake-repo");
        var exportedDir = Path.Combine(repoRoot, "exported");
        var loweredRoot = Path.Combine(repoRoot, "lowered");
        var templateDir = Path.Combine(repoRoot, "unity-project", "template");
        var targetDir = Path.Combine(_temp, "unity-target");
        var overlaysDir = Path.Combine(_temp, "overlays");
        var fakeUnityExe = Path.Combine(_temp, "Unity.exe");

        Directory.CreateDirectory(Path.Combine(exportedDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(exportedDir, "Packages"));
        Directory.CreateDirectory(Path.Combine(exportedDir, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(loweredRoot, "Assembly-CSharp"));
        Directory.CreateDirectory(templateDir);
        Directory.CreateDirectory(targetDir);
        Directory.CreateDirectory(overlaysDir);
        Directory.CreateDirectory(Path.Combine(repoRoot, "config"));

        File.WriteAllText(fakeUnityExe, "");
        File.WriteAllText(Path.Combine(exportedDir, "Packages", "manifest.json"), """{"dependencies":{"com.unity.modules.ui":"1.0.0"}}""");
        File.WriteAllText(Path.Combine(loweredRoot, "Assembly-CSharp", "Demo.cs"), "public class Demo {}\n");
        File.WriteAllText(
            Path.Combine(repoRoot, "game.yaml"),
            """
            game:
              name: Demo
              version: "1.0"
              unityVersion: "2022.3.99f1"
            datasets:
              exportedProjectDir: exported
              loweredRoot: lowered
            """);
        File.WriteAllText(
            Path.Combine(repoRoot, "config", "unity-project-bootstrap.yaml"),
            """
            unityProjectBootstrap:
              packages:
                com.unity.addressables: "1.19.4"
              dedupDummyShaders: true
              fixSerializeRefV1: true
            """);

        var yamlOverlay = Path.Combine(overlaysDir, "layer1.yaml");
        var jsonOverlay = Path.Combine(overlaysDir, "layer2.json");
        File.WriteAllText(
            yamlOverlay,
            """
            unityProjectBootstrap:
              urpMaterialVersion: 4
              packages:
                com.unity.cinemachine: "2.7.8"
            """);
        File.WriteAllText(jsonOverlay, """{"unityProjectBootstrap":{"primaryAssembly":null}}""");

        var loader = new UnityBootstrapConfigLoader(new RepoConfigService(new RepoManager()));
        var loaded = loader.Load(repoRoot, [yamlOverlay, jsonOverlay], phaseOverride: "prepare", dryRunOverride: true, targetDirOverride: targetDir);
        Assert.Null(loaded.PrimaryAssembly);
        Assert.Equal(4, loaded.UrpMaterialVersion);

        var result = await Cli.Wrap("dotnet")
            .WithArguments([
                typeof(Program).Assembly.Location,
                "unity",
                "bootstrap",
                "--repo-root", repoRoot,
                "--config", yamlOverlay,
                "--config", jsonOverlay,
                "--target-dir", targetDir,
                "--phase", "all",
                "--dry-run",
            ])
            .WithEnvironmentVariables(env => env.Set("UNITY_EXE", fakeUnityExe))
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        using var summary = JsonDocument.Parse(result.StandardOutput);
        Assert.Equal(targetDir, summary.RootElement.GetProperty("targetDir").GetString());
        Assert.True(summary.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.Equal(fakeUnityExe, summary.RootElement.GetProperty("unityExe").GetString());
        Assert.Equal(2, summary.RootElement.GetProperty("prepare").GetProperty("packagesMerged").GetInt32());
        Assert.True(summary.RootElement.GetProperty("prepare").GetProperty("urpProjectSettingsCreated").GetBoolean());
    }

    private static void WriteSyntheticUnityPackage(string path, IEnumerable<(string Name, string Content)> entries)
    {
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Optimal);
        using var tar = new TarWriter(gz, TarEntryFormat.Ustar);

        foreach (var (name, content) in entries)
        {
            var entry = new UstarTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
            };
            tar.WriteEntry(entry);
        }
    }
}
