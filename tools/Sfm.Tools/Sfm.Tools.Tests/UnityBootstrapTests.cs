using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Config;
using Sfm.Tools.Services.Unity.Bootstrap;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityBootstrapTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-bootstrap-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Fact]
    public void DeterministicGuid_ProducesStable32CharLowercaseHex()
    {
        var fixes = new UnityProjectFixesService();
        var first = fixes.DeterministicGuid("sfm-cs:Assets/Scripts/Game.StateMachine/State.cs");
        var second = fixes.DeterministicGuid("sfm-cs:Assets/Scripts/Game.StateMachine/State.cs");
        var other = fixes.DeterministicGuid("sfm-cs:Assets/Scripts/Game.StateMachine/Condition.cs");

        Assert.Equal(first, second);
        Assert.Matches("^[0-9a-f]{32}$", first);
        Assert.NotEqual(first, other);
    }

    [Fact]
    public void CompileMatchers_FiltersGeneratedCpp2IlAndBuildArtifacts()
    {
        var matchers = UnityBootstrapGlob.CompileMatchers(["Cpp2ILInjected/**", "*.csproj", "bin/**", "obj/**"]);
        Assert.True(UnityBootstrapGlob.IsExcluded("Cpp2ILInjected/Cpp2ILHelpers.cs", matchers));
        Assert.True(UnityBootstrapGlob.IsExcluded("Assembly-CSharp.csproj", matchers));
        Assert.True(UnityBootstrapGlob.IsExcluded("bin/Debug/net10.0/Assembly-CSharp.dll", matchers));
        Assert.True(UnityBootstrapGlob.IsExcluded("obj/project.assets.json", matchers));
        Assert.False(UnityBootstrapGlob.IsExcluded("SfmReconstructionAttribute.cs", matchers));
        Assert.False(UnityBootstrapGlob.IsExcluded("Game/Pool/PoolSO.cs", matchers));
    }

    [Fact]
    public void PatchManifestJson_MergesPinnedPackagesIdempotentlyAndPreservesExistingPins()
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
        Assert.Equal(2, dry.Configured);
        Assert.Equal(2, dry.Updated);
        Assert.Empty(dry.AddedMissing);
        Assert.False(File.Exists(Path.Combine(targetDir, "Packages", "manifest.json")));

        var applied = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: false);
        Assert.Equal(2, applied.Configured);
        Assert.Equal(2, applied.Updated);
        Assert.Empty(applied.AddedMissing);

        var second = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: false);
        Assert.Equal(2, second.Configured);
        Assert.Equal(0, second.Updated);

        var ensureSprite = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [UnityProjectFixesService.SpritePackageName] = UnityProjectFixesService.SpritePackageVersion,
        };

        var withSpriteDry = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: true, ensureSprite);
        Assert.Equal(1, withSpriteDry.Updated);
        Assert.Equal([UnityProjectFixesService.SpritePackageName], withSpriteDry.AddedMissing);

        var withSprite = fixes.PatchManifestJson(targetDir, exportedDir, packages, dryRun: false, ensureSprite);
        Assert.Equal(1, withSprite.Updated);
        Assert.Equal([UnityProjectFixesService.SpritePackageName], withSprite.AddedMissing);

        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(targetDir, "Packages", "manifest.json"))))
        {
            var keys = doc.RootElement.GetProperty("dependencies").EnumerateObject().Select(p => p.Name).ToArray();
            Assert.Equal(
                [UnityProjectFixesService.SpritePackageName, "com.unity.addressables", "com.unity.cinemachine", "com.unity.modules.ui"],
                keys);
        }

        // Existing custom version must never be overwritten by ensureIfMissing.
        var customManifest = """
            {
              "dependencies": {
                "com.unity.2d.sprite": "1.0.1",
                "com.unity.modules.ui": "1.0.0"
              }
            }
            """;
        File.WriteAllText(Path.Combine(targetDir, "Packages", "manifest.json"), customManifest);
        var keepPinned = fixes.PatchManifestJson(
            targetDir,
            exportedDir,
            new Dictionary<string, string>(StringComparer.Ordinal),
            dryRun: false,
            ensureSprite);
        Assert.Equal(0, keepPinned.Updated);
        Assert.Empty(keepPinned.AddedMissing);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(targetDir, "Packages", "manifest.json"))))
        {
            Assert.Equal("1.0.1", doc.RootElement.GetProperty("dependencies").GetProperty(UnityProjectFixesService.SpritePackageName).GetString());
        }
    }

    [Fact]
    public void EnsureFolderMetaTreeAndRemovePluginAndMeta_HandleAssetsFolderMetasAndStubDeletion()
    {
        var fixes = new UnityProjectFixesService();
        var root = Path.Combine(_temp, "meta-proj");
        var leaf = Path.Combine(root, "Assets", "Scripts", "Game.StateMachine");
        Directory.CreateDirectory(leaf);

        fixes.EnsureFolderMetaTree(root, leaf, dryRun: false);
        var meta = File.ReadAllText($"{leaf}.meta");
        Assert.Contains("folderAsset: yes", meta, StringComparison.Ordinal);
        Assert.Matches("guid: [0-9a-f]{32}", meta);

        var pluginsDir = Path.Combine(root, "Assets", "Plugins");
        Directory.CreateDirectory(pluginsDir);
        File.WriteAllText(Path.Combine(pluginsDir, "Stub.dll"), "");
        File.WriteAllText(Path.Combine(pluginsDir, "Stub.dll.meta"), "guid: 11111111111111111111111111111111\n");

        Assert.True(fixes.RemovePluginAndMeta(root, "Assets/Plugins/Stub.dll", dryRun: true));
        Assert.True(File.Exists(Path.Combine(pluginsDir, "Stub.dll")));
        Assert.True(fixes.RemovePluginAndMeta(root, "Assets/Plugins/Stub.dll", dryRun: false));
        Assert.False(fixes.RemovePluginAndMeta(root, "Assets/Plugins/Stub.dll", dryRun: false));
    }

    [Fact]
    public void UnpackUnityPackage_FiltersByPrefixPreservesMetaAndRejectsPathTraversal()
    {
        var unpacker = new UnityPackageUnpacker(new UnityProjectFixesService());
        var pkgPath = Path.Combine(_temp, "TMP Essential Resources.unitypackage");
        var targetDir = Path.Combine(_temp, "pkg-target");
        Directory.CreateDirectory(targetDir);

        WriteSyntheticUnityPackage(pkgPath, [
            ("aaaa1111/pathname", "Assets/TextMesh Pro/Shaders\n"),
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
        Assert.Equal(2, dry.MetasWritten);
        Assert.Equal(1, dry.DirsCreated);
        Assert.False(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Shaders", "TMP_SDF.shader")));

        var applied = unpacker.UnpackUnityPackage(pkgPath, targetDir, "Assets/TextMesh Pro/Shaders", dryRun: false);
        Assert.Equal(1, applied.FilesWritten);
        Assert.Equal(2, applied.MetasWritten);
        Assert.Equal(1, applied.DirsCreated);

        Assert.Equal(
            "Shader \"TextMeshPro/Distance Field\" {}\n",
            File.ReadAllText(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Shaders", "TMP_SDF.shader")));
        Assert.Contains(
            "guid: bbbb2222bbbb2222bbbb2222bbbb2222",
            File.ReadAllText(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Shaders", "TMP_SDF.shader.meta")),
            StringComparison.Ordinal);
        Assert.Contains(
            "guid: aaaa1111aaaa1111aaaa1111aaaa1111",
            File.ReadAllText(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Shaders.meta")),
            StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Fonts", "LiberationSans.ttf")));

        foreach (var evilPath in (string[])["../escape.txt", "Assets/TextMesh Pro/Shaders/../../escape.txt", "/etc/passwd"])
        {
            var evilPkg = Path.Combine(_temp, "evil.unitypackage");
            WriteSyntheticUnityPackage(evilPkg, [
                ("deadbeef/pathname", evilPath),
                ("deadbeef/asset", "owned"),
            ]);
            var ex = Assert.Throws<InvalidDataException>(() =>
                unpacker.UnpackUnityPackage(evilPkg, targetDir, "Assets/TextMesh Pro/Shaders", dryRun: false));
            Assert.Contains("path traversal rejected", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(_temp, "escape.txt")));
        }
    }

    [Fact]
    public void EnsureUrpProjectSettings_WritesIdempotentlyAndPreservesExisting()
    {
        var fixes = new UnityProjectFixesService();
        var root = Path.Combine(_temp, "urp");
        var settingsPath = Path.Combine(root, "ProjectSettings", "URPProjectSettings.asset");

        Assert.True(fixes.EnsureUrpProjectSettings(root, 4, dryRun: true));
        Assert.False(File.Exists(settingsPath));

        Assert.True(fixes.EnsureUrpProjectSettings(root, 4, dryRun: false));
        var content = File.ReadAllText(settingsPath);
        Assert.Contains("guid: 247994e1f5a72c2419c26a37e9334c01", content, StringComparison.Ordinal);
        Assert.Contains("m_LastMaterialVersion: 4", content, StringComparison.Ordinal);

        File.WriteAllText(settingsPath, content + "# preserved\n");
        Assert.False(fixes.EnsureUrpProjectSettings(root, 99, dryRun: false));
        Assert.Contains("# preserved", File.ReadAllText(settingsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void ScanAndFixAssetTreeAndRgbmPatch_DetectLightmapsSpritesAndFixOggMetaPreservingEol()
    {
        var fixes = new UnityProjectFixesService();
        var root = Path.Combine(_temp, "scan");
        var scenesDir = Path.Combine(root, "Assets", "Scenes", "Level1");
        var audioDir = Path.Combine(root, "Assets", "Audio");
        var texDir = Path.Combine(root, "Assets", "Textures");
        var editorDir = Path.Combine(root, "Assets", "Editor");
        var settingsDir = Path.Combine(root, "ProjectSettings");
        var settingsPath = Path.Combine(settingsDir, "ProjectSettings.asset");

        Directory.CreateDirectory(scenesDir);
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(texDir);
        Directory.CreateDirectory(editorDir);
        Directory.CreateDirectory(settingsDir);

        var baseSettingsLf = string.Join('\n', [
            "PlayerSettings:",
            "  mobileMTRendering: {}",
            "  m_BuildTargetGroupLightmapEncodingQuality: []",
            "  m_BuildTargetGroupLightmapSettings: []",
            "",
        ]);
        File.WriteAllText(settingsPath, baseSettingsLf);

        var zeroOggLf = Path.Combine(audioDir, "Music.ogg.meta");
        var zeroOggCrlf = Path.Combine(audioDir, "Sfx.ogg.meta");
        var customOgg = Path.Combine(audioDir, "Voice.ogg.meta");
        var nonAudioOgg = Path.Combine(audioDir, "Data.ogg.meta");

        var zeroLfContent = string.Join('\n', [
            "fileFormatVersion: 2",
            "AudioImporter:",
            "  defaultSettings:",
            "    compressionFormat: 1",
            "    quality: 0",
            "  output:",
            "    outputSettings:",
            "      quality: 0",
            "",
        ]);
        var zeroCrlfContent = string.Join("\r\n", [
            "fileFormatVersion: 2",
            "AudioImporter:",
            "  defaultSettings:",
            "    quality: 0",
            "",
        ]);
        var customContent = string.Join('\n', [
            "fileFormatVersion: 2",
            "AudioImporter:",
            "  defaultSettings:",
            "    quality: 0.5",
            "  output:",
            "    outputSettings:",
            "      quality: 0.75",
            "",
        ]);
        const string nonAudioContent = "fileFormatVersion: 2\nDefaultImporter:\n  quality: 0\n";

        File.WriteAllText(Path.Combine(scenesDir, "Lightmap-0.asset"), "Texture2D:\n  m_LightmapFormat: 0\n");
        File.WriteAllText(Path.Combine(texDir, "Albedo.png.meta"), "TextureImporter:\n  textureType: 0\n");
        File.WriteAllText(Path.Combine(editorDir, "Gizmo.png.meta"), "TextureImporter:\n  textureType: 8\n");
        File.WriteAllText(zeroOggLf, zeroLfContent);
        File.WriteAllText(zeroOggCrlf, zeroCrlfContent);
        File.WriteAllText(customOgg, customContent);
        File.WriteAllText(nonAudioOgg, nonAudioContent);

        var dryBaseline = fixes.ScanAndFixAssetTree(root, dryRun: true);
        Assert.Equal(new AssetTreeScanResult(false, false, 2), dryBaseline);
        Assert.Equal(zeroLfContent, File.ReadAllText(zeroOggLf));
        Assert.Equal(new RgbmLightmapPatchResult(false, false), fixes.PatchProjectSettingsForRgbmLightmaps(root, false, dryBaseline.RgbmDetected));

        File.WriteAllText(
            Path.Combine(scenesDir, "Lightmap-0_comp_light.texture2D"),
            "Texture2D:\n  m_LightmapFormat: 2\n  _typelessdata: deadbeef\n");
        File.WriteAllText(Path.Combine(texDir, "HudIcon.png.meta"), "TextureImporter:\n  textureType: 8\n");

        var dryFull = fixes.ScanAndFixAssetTree(root, dryRun: true);
        Assert.Equal(new AssetTreeScanResult(true, true, 2), dryFull);
        Assert.Equal(new RgbmLightmapPatchResult(true, true), fixes.PatchProjectSettingsForRgbmLightmaps(root, true, dryFull.RgbmDetected));
        Assert.Equal(baseSettingsLf, File.ReadAllText(settingsPath));

        var applied = fixes.ScanAndFixAssetTree(root, dryRun: false);
        Assert.Equal(new AssetTreeScanResult(true, true, 2), applied);
        Assert.Equal(zeroLfContent.Replace("quality: 0", "quality: 0.75", StringComparison.Ordinal), File.ReadAllText(zeroOggLf));
        Assert.Equal(zeroCrlfContent.Replace("quality: 0", "quality: 0.75", StringComparison.Ordinal), File.ReadAllText(zeroOggCrlf));
        Assert.Equal(customContent, File.ReadAllText(customOgg));
        Assert.Equal(nonAudioContent, File.ReadAllText(nonAudioOgg));

        Assert.Equal(new RgbmLightmapPatchResult(true, true), fixes.PatchProjectSettingsForRgbmLightmaps(root, false, applied.RgbmDetected));
        var expectedLf = string.Join('\n', [
            "PlayerSettings:",
            "  mobileMTRendering: {}",
            "  m_BuildTargetGroupLightmapEncodingQuality:",
            "  - m_BuildTarget: Standalone",
            "    m_EncodingQuality: 1",
            "  m_BuildTargetGroupLightmapSettings: []",
            "",
        ]);
        Assert.Equal(expectedLf, File.ReadAllText(settingsPath));

        var secondScan = fixes.ScanAndFixAssetTree(root, dryRun: false);
        Assert.Equal(new AssetTreeScanResult(true, true, 0), secondScan);
        Assert.Equal(new RgbmLightmapPatchResult(true, false), fixes.PatchProjectSettingsForRgbmLightmaps(root, false, secondScan.RgbmDetected));

        // CRLF preservation with .exr.meta RGBM lightmap
        File.Delete(Path.Combine(scenesDir, "Lightmap-0_comp_light.texture2D"));
        File.WriteAllText(Path.Combine(scenesDir, "Lightmap-0.exr.meta"), "TextureImporter:\r\n  m_LightmapFormat: 2\r\n");
        File.WriteAllText(settingsPath, baseSettingsLf.Replace("\n", "\r\n", StringComparison.Ordinal));

        var crlfScan = fixes.ScanAndFixAssetTree(root, dryRun: false);
        Assert.True(crlfScan.RgbmDetected);
        Assert.Equal(new RgbmLightmapPatchResult(true, true), fixes.PatchProjectSettingsForRgbmLightmaps(root, false, crlfScan.RgbmDetected));
        Assert.Equal(expectedLf.Replace("\n", "\r\n", StringComparison.Ordinal), File.ReadAllText(settingsPath));
    }

    [Fact]
    public void CaseCollisionPlanner_PreservesCollidingGuidsAndMonoBehaviourNames()
    {
        var planner = new UnityCaseCollisionPlanner();
        var src = Path.Combine(_temp, "cc-src");
        var dest = Path.Combine(_temp, "cc-dest");
        Directory.CreateDirectory(Path.Combine(src, "Mesh"));
        Directory.CreateDirectory(Path.Combine(src, "Scripts"));
        Directory.CreateDirectory(Path.Combine(src, "Resources"));

        File.WriteAllText(Path.Combine(src, "Mesh", "Water.asset"), "MESH-UPPER");
        File.WriteAllText(Path.Combine(src, "Mesh", "Water.asset.meta"), "guid: 11111111111111111111111111111111\n");
        File.WriteAllText(Path.Combine(src, "Mesh", "water.asset"), "MESH-LOWER");
        File.WriteAllText(Path.Combine(src, "Mesh", "water.asset.meta"), "guid: 22222222222222222222222222222222\n");

        File.WriteAllText(Path.Combine(src, "Mesh", "A.asset"), "A-UPPER");
        File.WriteAllText(Path.Combine(src, "Mesh", "a.asset"), "A-LOWER");
        File.WriteAllText(Path.Combine(src, "Mesh", "a__case2.asset"), "A-EXISTING-CASE2");

        File.WriteAllText(Path.Combine(src, "Scripts", "Widget.cs"), "public static class WidgetHelper {}");
        File.WriteAllText(Path.Combine(src, "Scripts", "Widget.cs.meta"), "guid: 33333333333333333333333333333333\n");
        File.WriteAllText(Path.Combine(src, "Scripts", "widget.cs"), "using UnityEngine;\npublic class widget : MonoBehaviour {}");
        File.WriteAllText(Path.Combine(src, "Scripts", "widget.cs.meta"), "guid: 44444444444444444444444444444444\n");

        File.WriteAllText(Path.Combine(src, "Resources", "Tone.mat"), "MAT-UPPER");
        File.WriteAllText(Path.Combine(src, "Resources", "tone.mat"), "MAT-LOWER");

        var plan = planner.PlanRemaps(src);
        Assert.Equal(
            [
                new CaseCollisionRemap("Mesh/a.asset", "Mesh/a__case3.asset", false, false),
                new CaseCollisionRemap("Mesh/water.asset", "Mesh/water__case2.asset", true, false),
                new CaseCollisionRemap("Resources/tone.mat", "Resources/tone__case2.mat", false, true),
                new CaseCollisionRemap("Scripts/Widget.cs", "Scripts/Widget__case2.cs", true, false),
            ],
            plan.Remaps);
        Assert.Equal(
            [
                "/Mesh/a.asset",
                "/Mesh/water.asset",
                "/Mesh/water.asset.meta",
                "/Resources/tone.mat",
                "/Scripts/Widget.cs",
                "/Scripts/Widget.cs.meta",
            ],
            plan.RsyncExcludes);
        Assert.Equal(@"/Mesh/a\[1\]\*\?.asset", UnityCaseCollisionPlanner.EscapeRsyncLiteralPattern("Mesh/a[1]*?.asset"));

        Assert.Equal(4, planner.ApplyRemaps(src, dest, plan.Remaps, dryRun: true));
        Assert.False(File.Exists(Path.Combine(dest, "Mesh", "water__case2.asset")));

        Assert.Equal(4, planner.ApplyRemaps(src, dest, plan.Remaps, dryRun: false));
        Assert.Equal("MESH-LOWER", File.ReadAllText(Path.Combine(dest, "Mesh", "water__case2.asset")));
        Assert.Equal("guid: 22222222222222222222222222222222\n", File.ReadAllText(Path.Combine(dest, "Mesh", "water__case2.asset.meta")));
        Assert.Equal("guid: 33333333333333333333333333333333\n", File.ReadAllText(Path.Combine(dest, "Scripts", "Widget__case2.cs.meta")));
        Assert.Equal(4, planner.ApplyRemaps(src, dest, plan.Remaps, dryRun: false));
    }

    [Fact]
    public async Task UnityBootstrapCli_SupportsRepeatableConfigOverlaysAndUnityExeEnvFallback()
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
        File.WriteAllText(
            jsonOverlay,
            """
            {
              "unityProjectBootstrap": {
                "primaryAssembly": null
              }
            }
            """);

        // Verify loader merges repeatable --config overlays in order and resolves paths cleanly.
        var loader = new UnityBootstrapConfigLoader(new RepoConfigService(new RepoManager()));
        var loaded = loader.Load(repoRoot, [yamlOverlay, jsonOverlay], phaseOverride: "prepare", dryRunOverride: true, targetDirOverride: targetDir);
        Assert.Null(loaded.PrimaryAssembly);
        Assert.Equal(4, loaded.UrpMaterialVersion);
        Assert.Equal("1.19.4", loaded.Packages["com.unity.addressables"]);
        Assert.Equal("2.7.8", loaded.Packages["com.unity.cinemachine"]);

        // Verify real CLI invocation honors --config, --target-dir, --phase, --dry-run, and UNITY_EXE fallback.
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
        Assert.Equal("all", summary.RootElement.GetProperty("phase").GetString());
        Assert.True(summary.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.Equal(fakeUnityExe, summary.RootElement.GetProperty("unityExe").GetString());
        Assert.Equal(2, summary.RootElement.GetProperty("prepare").GetProperty("packagesMerged").GetInt32());
        Assert.True(summary.RootElement.GetProperty("prepare").GetProperty("urpProjectSettingsCreated").GetBoolean());
        Assert.Equal(0, summary.RootElement.GetProperty("prepare").GetProperty("primaryScriptsCopied").GetInt32());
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
