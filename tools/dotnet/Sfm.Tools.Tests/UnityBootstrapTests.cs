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
    public void CaseCollisionPlanner_PreservesMonoBehaviourNames()
    {
        var planner = new UnityCaseCollisionPlanner();
        var src = Path.Combine(_temp, "cc-src");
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
                new CaseCollisionRemap("Mesh/water.asset", "Mesh/water__case2.asset"),
                new CaseCollisionRemap("Scripts/Widget.cs", "Scripts/Widget__case2.cs"),
            ],
            plan.Remaps);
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
