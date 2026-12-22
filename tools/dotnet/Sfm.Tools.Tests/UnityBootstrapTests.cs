using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Tools.Services.Unity.Bootstrap;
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
