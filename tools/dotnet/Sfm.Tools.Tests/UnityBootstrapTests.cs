using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Yaml;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityBootstrapTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-bootstrap-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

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
    public void FindShadowedResources_DetectsPackageCacheAndEmbeddedCollisionsAndIgnoresEditorAndSamples()
    {
        var fixes = new UnityProjectFixesService();
        var projectDir = Path.Combine(_temp, "shadow-project");

        void Touch(params string[] parts)
        {
            var full = Path.Combine([projectDir, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "x");
        }

        Touch("Assets", "Resources", "SimpleFileBrowserCanvas.prefab");
        Touch("Assets", "Resources", "SimpleFileBrowserCanvas.prefab.meta");
        Touch("Assets", "Resources", "UI", "Panel.prefab");
        Touch("Assets", "Editor", "Resources", "EditorOnly.asset");

        Touch("Library", "PackageCache", "com.yasirkula.simplefilebrowser@1.0.0", "Runtime", "Resources", "SimpleFileBrowserCanvas.prefab");
        Touch("Library", "PackageCache", "com.yasirkula.simplefilebrowser@1.0.0", "Runtime", "Resources", "SimpleFileBrowserCanvas.prefab.meta");
        Touch("Library", "PackageCache", "com.yasirkula.simplefilebrowser@1.0.0", "Samples~", "Resources", "SimpleFileBrowserCanvas.prefab");
        Touch("Library", "PackageCache", "com.yasirkula.simplefilebrowser@1.0.0", "Editor", "Resources", "EditorOnly.asset");
        Touch("Packages", "com.custom.panels", "Resources", "UI", "Panel.prefab");

        var warnings = fixes.FindShadowedResources(projectDir);

        Assert.Equal(2, warnings.Count);
        Assert.Equal("SimpleFileBrowserCanvas", warnings[0].ResourcePath);
        Assert.Equal("Assets/Resources/SimpleFileBrowserCanvas.prefab", warnings[0].AssetPath);
        Assert.Equal("Library/PackageCache/com.yasirkula.simplefilebrowser@1.0.0/Runtime/Resources/SimpleFileBrowserCanvas.prefab", warnings[0].PackagePath);

        Assert.Equal("UI/Panel", warnings[1].ResourcePath);
        Assert.Equal("Assets/Resources/UI/Panel.prefab", warnings[1].AssetPath);
        Assert.Equal("Packages/com.custom.panels/Resources/UI/Panel.prefab", warnings[1].PackagePath);
    }

    [Fact]
    public void DeterministicScriptAndAsmdefMetas_AreStableAcrossCleanRunsAndPreserveExisting()
    {
        var fixes = new UnityProjectFixesService();
        var run1 = Path.Combine(_temp, "meta-run1");
        var run2 = Path.Combine(_temp, "meta-run2");

        foreach (var root in (string[])[run1, run2])
        {
            var editorDir = Path.Combine(root, "Assets", "Editor", "Sfm");
            Directory.CreateDirectory(editorDir);
            var cs = Path.Combine(editorDir, "SfmBuildTools.cs");
            var asmdef = Path.Combine(editorDir, "Sfm.Editor.asmdef");
            File.WriteAllText(cs, "public class SfmBuildTools {}");
            File.WriteAllText(asmdef, """{"name":"Sfm.Editor"}""");

            fixes.WriteFolderMetaIfMissing(root, editorDir);
            fixes.WriteCsMetaIfMissing(root, cs);
            fixes.WriteAsmdefMetaIfMissing(root, asmdef);
        }

        Assert.Equal(
            File.ReadAllText(Path.Combine(run1, "Assets", "Editor", "Sfm", "SfmBuildTools.cs.meta")),
            File.ReadAllText(Path.Combine(run2, "Assets", "Editor", "Sfm", "SfmBuildTools.cs.meta")));
        Assert.Equal(
            File.ReadAllText(Path.Combine(run1, "Assets", "Editor", "Sfm", "Sfm.Editor.asmdef.meta")),
            File.ReadAllText(Path.Combine(run2, "Assets", "Editor", "Sfm", "Sfm.Editor.asmdef.meta")));

        var existingMetaPath = Path.Combine(run1, "Assets", "Editor", "Sfm", "SfmBuildTools.cs.meta");
        const string customMeta = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n";
        File.WriteAllText(existingMetaPath, customMeta);
        fixes.WriteCsMetaIfMissing(run1, Path.Combine(run1, "Assets", "Editor", "Sfm", "SfmBuildTools.cs"));
        Assert.Equal(customMeta, File.ReadAllText(existingMetaPath));
    }

    [Fact]
    public void UnpackUnityPackage_SkipsShadowedResourcesCaseInsensitivelyAndOmitsEmptyResourcesDirs()
    {
        var unpacker = new UnityPackageUnpacker(new UnityProjectFixesService(), NullLogger<UnityPackageUnpacker>.Instance);
        var pkgPath = Path.Combine(_temp, "TMP Essential Resources.unitypackage");

        WriteSyntheticUnityPackage(pkgPath, [
            ("aaaa0001/pathname", "Assets/TextMesh Pro"),
            ("aaaa0001/asset.meta", "fileFormatVersion: 2\nguid: aaaa0001aaaa0001aaaa0001aaaa0001\nfolderAsset: yes\n"),
            ("aaaa0002/pathname", "Assets/TextMesh Pro/Resources"),
            ("aaaa0002/asset.meta", "fileFormatVersion: 2\nguid: aaaa0002aaaa0002aaaa0002aaaa0002\nfolderAsset: yes\n"),
            ("aaaa0003/pathname", "Assets/TextMesh Pro/Resources/Fonts & Materials"),
            ("aaaa0003/asset.meta", "fileFormatVersion: 2\nguid: aaaa0003aaaa0003aaaa0003aaaa0003\nfolderAsset: yes\n"),
            ("aaaa0004/pathname", "Assets/TextMesh Pro/Resources/TMP Settings.asset"),
            ("aaaa0004/asset", "pkg-tmp-settings"),
            ("aaaa0004/asset.meta", "fileFormatVersion: 2\nguid: aaaa0004aaaa0004aaaa0004aaaa0004\n"),
            ("aaaa0005/pathname", "Assets/TextMesh Pro/Resources/Fonts & Materials/LiberationSans SDF.asset"),
            ("aaaa0005/asset", "pkg-liberation-sdf"),
            ("aaaa0005/asset.meta", "fileFormatVersion: 2\nguid: aaaa0005aaaa0005aaaa0005aaaa0005\n"),
            ("aaaa0006/pathname", "Assets/TextMesh Pro/Shaders"),
            ("aaaa0006/asset.meta", "fileFormatVersion: 2\nguid: aaaa0006aaaa0006aaaa0006aaaa0006\nfolderAsset: yes\n"),
            ("aaaa0007/pathname", "Assets/TextMesh Pro/Shaders/TMP_SDF.shader"),
            ("aaaa0007/asset", "Shader \"TextMeshPro/Distance Field\" {}\n"),
            ("aaaa0007/asset.meta", "fileFormatVersion: 2\nguid: aaaa0007aaaa0007aaaa0007aaaa0007\n"),
        ]);

        // Case 1: Project already has game-exported TMP assets under Assets/Resources/ (with lowercase subfolder).
        var shadowedTarget = Path.Combine(_temp, "tmp-shadowed");
        Directory.CreateDirectory(Path.Combine(shadowedTarget, "Assets", "Resources", "fonts & materials"));
        File.WriteAllText(Path.Combine(shadowedTarget, "Assets", "Resources", "TMP Settings.asset"), "game-tmp-settings");
        File.WriteAllText(Path.Combine(shadowedTarget, "Assets", "Resources", "fonts & materials", "LiberationSans SDF.asset"), "game-liberation-sdf");

        var shadowedRes = unpacker.UnpackUnityPackage(pkgPath, shadowedTarget, "Assets/TextMesh Pro", dryRun: false);
        Assert.Equal(2, shadowedRes.SkippedShadowedFiles);
        Assert.Equal(1, shadowedRes.FilesWritten);
        Assert.True(File.Exists(Path.Combine(shadowedTarget, "Assets", "TextMesh Pro", "Shaders", "TMP_SDF.shader")));
        Assert.False(Directory.Exists(Path.Combine(shadowedTarget, "Assets", "TextMesh Pro", "Resources")));
        Assert.False(File.Exists(Path.Combine(shadowedTarget, "Assets", "TextMesh Pro", "Resources.meta")));

        // Case 2: Clean project without game-exported Resources/ unpacks everything and stays idempotent on re-run.
        var cleanTarget = Path.Combine(_temp, "tmp-clean");
        Directory.CreateDirectory(Path.Combine(cleanTarget, "Assets"));

        var cleanRes = unpacker.UnpackUnityPackage(pkgPath, cleanTarget, "Assets/TextMesh Pro", dryRun: false);
        Assert.Equal(0, cleanRes.SkippedShadowedFiles);
        Assert.Equal(3, cleanRes.FilesWritten);
        Assert.True(File.Exists(Path.Combine(cleanTarget, "Assets", "TextMesh Pro", "Resources", "TMP Settings.asset")));
        Assert.True(File.Exists(Path.Combine(cleanTarget, "Assets", "TextMesh Pro", "Shaders", "TMP_SDF.shader")));

        var rerunRes = unpacker.UnpackUnityPackage(pkgPath, cleanTarget, "Assets/TextMesh Pro", dryRun: false);
        Assert.Equal(0, rerunRes.SkippedShadowedFiles);
        Assert.Equal(3, rerunRes.FilesWritten);
    }

    [Fact]
    public void EnsureXrEditorBuildSettings_UpgradesGeneralSettingsCreatesOpenXrPackageSettingsPatchesEditorBuildSettingsAndIsIdempotent()
    {
        var xrSettings = new UnityXrSettingsService(new UnityProjectFixesService());
        var projectDir = Path.Combine(_temp, "xr-project");

        void Write(string relPath, string content)
        {
            var full = Path.Combine(projectDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        const string perBuildTargetScriptGuid = "d2dc886499c26824283350fa532d087d";
        const string openXrPkgScriptGuid = "9f0ebc320a151d3408ea1e9fce54d40e";
        const string generalAssetGuid = "92a8846984b8dd02c79c3daa836ae05d";
        const string managerAssetGuid = "f573d5e2ce13894dcf38344368a5e487";
        const string openXrAssetGuid = "4703f713b6e5e65d1e3110cf93da2e22";

        Write("Library/PackageCache/com.unity.xr.management@4.4.0/Editor/XRGeneralSettingsPerBuildTarget.cs",
            "namespace UnityEditor.XR.Management { public class XRGeneralSettingsPerBuildTarget {} }\n");
        Write("Library/PackageCache/com.unity.xr.management@4.4.0/Editor/XRGeneralSettingsPerBuildTarget.cs.meta",
            $"fileFormatVersion: 2\nguid: {perBuildTargetScriptGuid}\n");
        Write("Library/PackageCache/com.unity.xr.openxr@1.12.1/Editor/OpenXRPackageSettings.cs",
            "namespace UnityEditor.XR.OpenXR { internal class OpenXRPackageSettings {} }\n");
        Write("Library/PackageCache/com.unity.xr.openxr@1.12.1/Editor/OpenXRPackageSettings.cs.meta",
            $"fileFormatVersion: 2\nguid: {openXrPkgScriptGuid}\n");

        // Deliberately use non-hardcoded asset filenames to verify structural detection.
        Write("Assets/MonoBehaviour/CustomXrGeneral.asset", $$"""
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              m_ObjectHideFlags: 0
              m_Script: {fileID: 11500000, guid: d236b7d11115f2143951f1e14045df39, type: 3}
              m_Name: CustomXrGeneral
              m_EditorClassIdentifier: 
              m_LoaderManagerInstance: {fileID: 11400000, guid: {{managerAssetGuid}}, type: 2}
              m_InitManagerOnStart: 1
            """ + "\n");
        Write("Assets/MonoBehaviour/CustomXrGeneral.asset.meta", $"fileFormatVersion: 2\nguid: {generalAssetGuid}\n");

        Write("Assets/MonoBehaviour/CustomOpenXr.asset", """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              m_ObjectHideFlags: 0
              m_Script: {fileID: 11500000, guid: 0a1623943882f9f2394b1b55372d8706, type: 3}
              m_Name: CustomOpenXr
              m_EditorClassIdentifier: 
              features:
              - {fileID: 11400000, guid: 7c1a81d53ec56f8b72027a906f2876cb, type: 2}
              m_renderMode: 0
              m_depthSubmissionMode: 0
            """ + "\n");
        Write("Assets/MonoBehaviour/CustomOpenXr.asset.meta", $"fileFormatVersion: 2\nguid: {openXrAssetGuid}\n");

        const string initialBuildSettings = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1045 &1
            EditorBuildSettings:
              serializedVersion: 2
              m_ObjectHideFlags: 0
              m_Scenes: []
              m_configObjects: {}
            """;
        Write("ProjectSettings/EditorBuildSettings.asset", initialBuildSettings + "\n");

        var dry = xrSettings.EnsureXrEditorBuildSettings(projectDir, dryRun: true);
        Assert.Equal(1, dry.GeneralSettingsUpgraded);
        Assert.Equal(1, dry.OpenXrPackageSettingsCreated);
        Assert.Equal(2, dry.EditorBuildSettingsEntriesAdded);
        Assert.False(File.Exists(Path.Combine(projectDir, "Assets", "XR", "Settings", "OpenXR Package Settings.asset")));

        var applied = xrSettings.EnsureXrEditorBuildSettings(projectDir, dryRun: false);
        Assert.Equal(1, applied.GeneralSettingsUpgraded);
        Assert.Equal(1, applied.OpenXrPackageSettingsCreated);
        Assert.Equal(2, applied.EditorBuildSettingsEntriesAdded);

        var upgradedGeneral = File.ReadAllText(Path.Combine(projectDir, "Assets", "MonoBehaviour", "CustomXrGeneral.asset"));
        Assert.Contains($"guid: {perBuildTargetScriptGuid}", upgradedGeneral);
        Assert.Contains("Keys: 01000000", upgradedGeneral);
        Assert.Contains($"guid: {managerAssetGuid}", upgradedGeneral);

        var openXrPkgAsset = Path.Combine(projectDir, "Assets", "XR", "Settings", "OpenXR Package Settings.asset");
        Assert.True(File.Exists(openXrPkgAsset));
        Assert.Contains($"guid: {openXrPkgScriptGuid}", File.ReadAllText(openXrPkgAsset));
        Assert.Contains($"guid: {openXrAssetGuid}", File.ReadAllText(openXrPkgAsset));

        var patchedBuildSettings = File.ReadAllText(Path.Combine(projectDir, "ProjectSettings", "EditorBuildSettings.asset"));
        Assert.Contains($"com.unity.xr.management.loader_settings: {{fileID: 11400000, guid: {generalAssetGuid}, type: 2}}", patchedBuildSettings);
        Assert.Contains("com.unity.xr.openxr.settings4: {fileID: 11400000, guid: ", patchedBuildSettings);

        // Idempotent on second run.
        var second = xrSettings.EnsureXrEditorBuildSettings(projectDir, dryRun: false);
        Assert.Equal(new XrEditorSettingsFixResult(0, 0, 0), second);

        // Non-XR project must remain untouched.
        var nonXrDir = Path.Combine(_temp, "non-xr-project");
        Directory.CreateDirectory(Path.Combine(nonXrDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(nonXrDir, "ProjectSettings"));
        var nonXrBuildSettings = Path.Combine(nonXrDir, "ProjectSettings", "EditorBuildSettings.asset");
        File.WriteAllText(nonXrBuildSettings, initialBuildSettings + "\n");
        var nonXrRes = xrSettings.EnsureXrEditorBuildSettings(nonXrDir, dryRun: false);
        Assert.Equal(new XrEditorSettingsFixResult(0, 0, 0), nonXrRes);
        Assert.Equal(initialBuildSettings + "\n", File.ReadAllText(nonXrBuildSettings));
    }

    [Fact]
    public void EnsureXrEditorBuildSettings_WorksBeforePackageCacheExistsPreservesSubAssetsQuotesNameAndWarnsOnNullManager()
    {
        var xrSettings = new UnityXrSettingsService(new UnityProjectFixesService());
        var projectDir = Path.Combine(_temp, "xr-prepare-no-cache");

        void Write(string relPath, string content)
        {
            var full = Path.Combine(projectDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        const string generalAssetGuid = "92a8846984b8dd02c79c3daa836ae05d";
        const string managerAssetGuid = "f573d5e2ce13894dcf38344368a5e487";
        const string openXrAssetGuid = "4703f713b6e5e65d1e3110cf93da2e22";

        // Fresh project during Phase 1 prepare: Packages/manifest.json declares XR packages, NO Library/PackageCache/.
        Write("Packages/manifest.json", """
            {
              "dependencies": {
                "com.unity.xr.management": "4.4.0",
                "com.unity.xr.openxr": "1.12.1"
              }
            }
            """);

        // Multi-document XRGeneralSettings with an existing &11400001 sub-asset and YAML-special characters in m_Name.
        Write("Assets/MonoBehaviour/XRGeneralSettings.asset", $$"""
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              m_ObjectHideFlags: 0
              m_Script: {fileID: 11500000, guid: d236b7d11115f2143951f1e14045df39, type: 3}
              m_Name: "XR: General [PC]"
              m_EditorClassIdentifier: 
              m_LoaderManagerInstance: {fileID: 11400000, guid: {{managerAssetGuid}}, type: 2}
              m_InitManagerOnStart: 1
            --- !u!114 &11400001
            MonoBehaviour:
              m_ObjectHideFlags: 0
              m_Name: ExistingSubAsset
              m_CustomFlag: 42
            """ + "\n");
        Write("Assets/MonoBehaviour/XRGeneralSettings.asset.meta", $"fileFormatVersion: 2\nguid: {generalAssetGuid}\n");

        // Large OpenXRSettings.asset (> 4 KB of feature entries before m_depthSubmissionMode).
        var featuresBuilder = new StringBuilder();
        for (var i = 0; i < 80; i++)
            featuresBuilder.Append($"  - {{fileID: 11400000, guid: {i:x32}, type: 2}}\n");
        Write("Assets/MonoBehaviour/LargeOpenXr.asset", $$"""
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              m_ObjectHideFlags: 0
              m_Script: {fileID: 11500000, guid: 0a1623943882f9f2394b1b55372d8706, type: 3}
              m_Name: LargeOpenXr
              m_EditorClassIdentifier: 
              features:
            {{featuresBuilder}}  m_renderMode: 0
              m_depthSubmissionMode: 0
            """ + "\n");
        Write("Assets/MonoBehaviour/LargeOpenXr.asset.meta", $"fileFormatVersion: 2\nguid: {openXrAssetGuid}\n");

        Write("ProjectSettings/EditorBuildSettings.asset", """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1045 &1
            EditorBuildSettings:
              serializedVersion: 2
              m_ObjectHideFlags: 0
              m_Scenes: []
              m_configObjects: {}
            """ + "\n");

        var res = xrSettings.EnsureXrEditorBuildSettings(projectDir, dryRun: false);
        Assert.Equal(1, res.GeneralSettingsUpgraded);
        Assert.Equal(1, res.OpenXrPackageSettingsCreated);
        Assert.Equal(2, res.EditorBuildSettingsEntriesAdded);
        Assert.Null(res.Warnings);

        var upgradedText = File.ReadAllText(Path.Combine(projectDir, "Assets", "MonoBehaviour", "XRGeneralSettings.asset"));
        Assert.Contains("guid: d2dc886499c26824283350fa532d087d", upgradedText);
        Assert.Contains("--- !u!114 &11400002", upgradedText); // avoided collision with existing &11400001
        Assert.Contains("- {fileID: 11400002}", upgradedText);
        Assert.Contains("m_Name: ExistingSubAsset", upgradedText); // preserved non-main sub-asset
        Assert.Contains("m_Name: \"XR: General [PC]\"", upgradedText); // YAML-quoted special name

        // Must parse back cleanly as Unity YAML!
        Assert.True(UnityYamlFile.TryLoad(
            Path.Combine(projectDir, "Assets", "MonoBehaviour", "XRGeneralSettings.asset"), out var parsedYaml));
        Assert.Equal(3, parsedYaml!.Documents.Count);

        var openXrPkgText = File.ReadAllText(Path.Combine(projectDir, "Assets", "XR", "Settings", "OpenXR Package Settings.asset"));
        Assert.Contains("guid: 9f0ebc320a151d3408ea1e9fce54d40e", openXrPkgText);
        Assert.Contains($"guid: {openXrAssetGuid}", openXrPkgText);

        // Now verify warning when an existing XRGeneralSettingsPerBuildTarget has null m_LoaderManagerInstance
        // while an exported XRManagerSettings exists.
        var brokenDir = Path.Combine(_temp, "xr-broken-null-manager");
        void WriteBroken(string relPath, string content)
        {
            var full = Path.Combine(brokenDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        WriteBroken("Packages/manifest.json", """{"dependencies":{"com.unity.xr.management":"4.4.0"}}""");
        WriteBroken("Assets/XR/XRGeneralSettingsPerBuildTarget.asset", """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400001
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: d236b7d11115f2143951f1e14045df39, type: 3}
              m_Name: Standalone
              m_LoaderManagerInstance: {fileID: 0}
              m_InitManagerOnStart: 1
            --- !u!114 &11400000
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: d2dc886499c26824283350fa532d087d, type: 3}
              m_Name: XRGeneralSettingsPerBuildTarget
              Keys: 01000000
              Values:
              - {fileID: 11400001}
            """ + "\n");
        WriteBroken("Assets/XR/XRGeneralSettingsPerBuildTarget.asset.meta", "fileFormatVersion: 2\nguid: 11112222333344445555666677778888\n");
        WriteBroken("Assets/MonoBehaviour/Standalone Providers.asset", """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              m_Name: Standalone Providers
              m_RequiresSettingsUpdate: 0
              m_AutomaticLoading: 0
              m_AutomaticRunning: 0
              m_Loaders:
              - {fileID: 11400000, guid: d4661e78295104ffa562a3eb522e961d, type: 2}
            """ + "\n");
        WriteBroken("Assets/MonoBehaviour/Standalone Providers.asset.meta", $"fileFormatVersion: 2\nguid: {managerAssetGuid}\n");
        WriteBroken("ProjectSettings/EditorBuildSettings.asset", """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1045 &1
            EditorBuildSettings:
              serializedVersion: 2
              m_ObjectHideFlags: 0
              m_Scenes: []
              m_configObjects: {}
            """ + "\n");

        var brokenRes = xrSettings.EnsureXrEditorBuildSettings(brokenDir, dryRun: false);
        Assert.NotNull(brokenRes.Warnings);
        var warning = Assert.Single(brokenRes.Warnings);
        Assert.Contains("m_LoaderManagerInstance={fileID: 0}", warning, StringComparison.Ordinal);
        Assert.Contains("Standalone Providers.asset", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void UnpackUnityPackage_SameStemSiblingsStayIdempotentAndDifferentExtensionsDoNotShadow()
    {
        var unpacker = new UnityPackageUnpacker(new UnityProjectFixesService(), NullLogger<UnityPackageUnpacker>.Instance);
        var pkgPath = Path.Combine(_temp, "TMP Sibling Resources.unitypackage");

        WriteSyntheticUnityPackage(pkgPath, [
            ("aaaa0001/pathname", "Assets/TextMesh Pro/Resources/Sprite Assets/EmojiOne.asset"),
            ("aaaa0001/asset", "emoji-asset-bytes"),
            ("aaaa0001/asset.meta", "fileFormatVersion: 2\nguid: aaaa0001aaaa0001aaaa0001aaaa0001\n"),
            ("aaaa0002/pathname", "Assets/TextMesh Pro/Resources/Sprite Assets/EmojiOne.png"),
            ("aaaa0002/asset", "emoji-png-bytes"),
            ("aaaa0002/asset.meta", "fileFormatVersion: 2\nguid: aaaa0002aaaa0002aaaa0002aaaa0002\n"),
            ("aaaa0003/pathname", "Assets/TextMesh Pro/Resources/Fonts/Arial.asset"),
            ("aaaa0003/asset", "arial-sdf-asset"),
            ("aaaa0003/asset.meta", "fileFormatVersion: 2\nguid: aaaa0003aaaa0003aaaa0003aaaa0003\n"),
            ("aaaa0004/pathname", "Assets/TextMesh Pro/Resources/Fonts/Arial.ttf"),
            ("aaaa0004/asset", "pkg-arial-ttf"),
            ("aaaa0004/asset.meta", "fileFormatVersion: 2\nguid: aaaa0004aaaa0004aaaa0004aaaa0004\n"),
        ]);

        var targetDir = Path.Combine(_temp, "tmp-sibling-target");
        Directory.CreateDirectory(Path.Combine(targetDir, "Assets", "Resources", "Fonts"));
        // Pre-existing Fonts/Arial.ttf must shadow package Arial.ttf, NOT package Arial.asset!
        File.WriteAllText(Path.Combine(targetDir, "Assets", "Resources", "Fonts", "Arial.ttf"), "game-arial-ttf");

        var first = unpacker.UnpackUnityPackage(pkgPath, targetDir, "Assets/TextMesh Pro", dryRun: false);
        Assert.Equal(1, first.SkippedShadowedFiles); // Only Arial.ttf skipped
        Assert.Equal(3, first.FilesWritten); // EmojiOne.asset, EmojiOne.png, Arial.asset
        Assert.True(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Resources", "Sprite Assets", "EmojiOne.asset")));
        Assert.True(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Resources", "Sprite Assets", "EmojiOne.png")));
        Assert.True(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Resources", "Fonts", "Arial.asset")));
        Assert.False(File.Exists(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Resources", "Fonts", "Arial.ttf")));

        // Re-running bootstrap on the same package with same-stem siblings (EmojiOne.asset + EmojiOne.png) must remain 100% idempotent!
        var second = unpacker.UnpackUnityPackage(pkgPath, targetDir, "Assets/TextMesh Pro", dryRun: false);
        Assert.Equal(1, second.SkippedShadowedFiles);
        Assert.Equal(3, second.FilesWritten);
        Assert.Equal("emoji-asset-bytes", File.ReadAllText(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Resources", "Sprite Assets", "EmojiOne.asset")));
        Assert.Equal("emoji-png-bytes", File.ReadAllText(Path.Combine(targetDir, "Assets", "TextMesh Pro", "Resources", "Sprite Assets", "EmojiOne.png")));
    }

    [Fact]
    public void InstallExternalPlugin_AppliesCaseInsensitiveExcludesPrunesStaleAndBlocksTraversal()
    {
        var fixes = new UnityProjectFixesService();
        var srcDir = Path.Combine(_temp, "native-plugins");
        var targetDir = Path.Combine(_temp, "ext-target");
        Directory.CreateDirectory(Path.Combine(srcDir, "UnityOpenXR"));
        Directory.CreateDirectory(Path.Combine(srcDir, "MicrosoftOpenXRPlugin"));
        Directory.CreateDirectory(targetDir);

        File.WriteAllText(Path.Combine(srcDir, "steam_api64.dll"), "steam");
        File.WriteAllText(Path.Combine(srcDir, "OVRPlugin.dll"), "ovr");
        File.WriteAllText(Path.Combine(srcDir, "UnityOpenXR", "UnitySubsystemsManifest.json"), "upm");
        File.WriteAllText(Path.Combine(srcDir, "MicrosoftOpenXRPlugin", "UnitySubsystemsManifest.json"), "ms");

        // Pre-seed stale excluded files from a prior run without exclude
        var destDir = Path.Combine(targetDir, "Assets", "Plugins", "x86_64");
        Directory.CreateDirectory(Path.Combine(destDir, "UnityOpenXR"));
        File.WriteAllText(Path.Combine(destDir, "OVRPlugin.dll"), "stale-ovr");
        File.WriteAllText(Path.Combine(destDir, "OVRPlugin.dll.meta"), "stale-meta");
        File.WriteAllText(Path.Combine(destDir, "UnityOpenXR", "UnitySubsystemsManifest.json"), "stale-upm");

        var spec = new ExternalPluginSpec
        {
            Source = srcDir,
            Dest = "Assets/Plugins/x86_64",
            PreserveMeta = false,
            Exclude = ["ovrplugin.dll", "UnityOpenXR"],
        };

        // Dry-run must not copy or prune
        fixes.InstallExternalPlugin(targetDir, exportedProjectDir: targetDir, spec, dryRun: true);
        Assert.False(File.Exists(Path.Combine(destDir, "steam_api64.dll")));
        Assert.True(File.Exists(Path.Combine(destDir, "OVRPlugin.dll")));

        // Apply copies non-excluded files and prunes stale excluded files/dirs + .meta
        fixes.InstallExternalPlugin(targetDir, exportedProjectDir: targetDir, spec, dryRun: false);
        Assert.True(File.Exists(Path.Combine(destDir, "steam_api64.dll")));
        Assert.True(File.Exists(Path.Combine(destDir, "MicrosoftOpenXRPlugin", "UnitySubsystemsManifest.json")));
        Assert.False(File.Exists(Path.Combine(destDir, "OVRPlugin.dll")));
        Assert.False(File.Exists(Path.Combine(destDir, "OVRPlugin.dll.meta")));
        Assert.False(Directory.Exists(Path.Combine(destDir, "UnityOpenXR")));

        // Path traversal / empty dest must fail even in dry-run
        Assert.Throws<InvalidDataException>(() => fixes.InstallExternalPlugin(
            targetDir, targetDir, new ExternalPluginSpec { Source = srcDir, Dest = "../escaped", PreserveMeta = false }, dryRun: true));
        Assert.Throws<InvalidDataException>(() => fixes.InstallExternalPlugin(
            targetDir, targetDir, new ExternalPluginSpec { Source = srcDir, Dest = "/tmp/abs", PreserveMeta = false }, dryRun: true));
        Assert.Throws<InvalidDataException>(() => fixes.InstallExternalPlugin(
            targetDir, targetDir, new ExternalPluginSpec { Source = srcDir, Dest = "  ", PreserveMeta = false }, dryRun: true));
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
