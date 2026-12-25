using System.Text.Json.Nodes;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityUpgradeTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"sfm-unity-upgrade-test-{Guid.NewGuid():N}");

    public UnityUpgradeTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task Upgrade_StagesGuidMappedMergeWithTwoParentsAndRecordsConflictStages()
    {
        var repoRoot = Path.Combine(_tempRoot, "repo");
        var unityDir = Path.Combine(_tempRoot, "unity");
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(unityDir);

        WriteFile(repoRoot, "game.yaml", $$"""
            game:
              name: TestGame
              version: "1.1.0"
              unityVersion: "2022.3.0f1"
              scriptingBackend: mono
            unityProject:
              localDir: "{{unityDir}}"
            """);

        await RunGitAsync(unityDir, "init", "-b", "main");
        await RunGitAsync(unityDir, "config", "user.name", "Test");
        await RunGitAsync(unityDir, "config", "user.email", "test@local");

        WriteAssetWithMeta(unityDir, "Assets/Scripts/Assembly-CSharp/MovedGraph.cs",
            "public class MovedGraph { public int Version = 1; }\n",
            "11111111111111111111111111111111");
        WriteAssetWithMeta(unityDir, "Assets/Scripts/Assembly-CSharp/SharedEdit.cs",
            "public class SharedEdit\n{\n    public int Top = 1;\n    public int Middle = 0;\n    public int Bottom = 1;\n}\n",
            "22222222222222222222222222222222");
        WriteAssetWithMeta(unityDir, "Assets/Shader/Water.shader",
            "Shader \"Custom/Water\" { /* DummyShader v1 */ }\n",
            "33333333333333333333333333333333");
        WriteAssetWithMeta(unityDir, "Assets/Obsolete/OldProp.prefab",
            "prefab-v1\n",
            "44444444444444444444444444444444");
        WriteAssetWithMeta(unityDir, "Assets/Material/Tile.png",
            "png-v1\n",
            "55555555555555555555555555555555");
        WriteFolderMeta(unityDir, "Assets/Material", "ffffffffffffffffffffffffffffffff");
        WriteFolderMeta(unityDir, "Assets/Scripts", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        WriteFolderMeta(unityDir, "Assets/Scripts/Assembly-CSharp", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        WriteFolderMeta(unityDir, "Assets/Shader", "cccccccccccccccccccccccccccccccc");
        WriteFolderMeta(unityDir, "Assets/Obsolete", "dddddddddddddddddddddddddddddddd");

        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "Initial bootstrap 1.0.0");
        await RunGitAsync(unityDir, "branch", "sfm/upstream");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.0.0", "-m", "sfm/upstream-v1.0.0");

        Directory.CreateDirectory(Path.Combine(unityDir, "Assets", "Scripts", "Cinematics"));
        WriteFolderMeta(unityDir, "Assets/Scripts/Cinematics", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");
        File.Move(
            Path.Combine(unityDir, "Assets/Scripts/Assembly-CSharp/MovedGraph.cs"),
            Path.Combine(unityDir, "Assets/Scripts/Cinematics/MovedGraph.cs"));
        File.Move(
            Path.Combine(unityDir, "Assets/Scripts/Assembly-CSharp/MovedGraph.cs.meta"),
            Path.Combine(unityDir, "Assets/Scripts/Cinematics/MovedGraph.cs.meta"));

        WriteFile(unityDir, "Assets/Scripts/Assembly-CSharp/SharedEdit.cs",
            "public class SharedEdit\n{\n    public int Top = 99;\n    public int Middle = 0;\n    public int Bottom = 1;\n}\n");
        WriteFile(unityDir, "Assets/Shader/Water.shader",
            "Shader \"Custom/Water\" { SubShader { Pass { CGPROGRAM /* Real HLSL */ ENDCG } } }\n");

        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "Stage 3a fixes and reorg");

        // Advance sfm/upstream to v1.1.0 and tag once converged
        await RunGitAsync(unityDir, "checkout", "sfm/upstream");
        WriteFile(unityDir, "Assets/Scripts/Assembly-CSharp/MovedGraph.cs",
            "// Completely rewritten in v1.1.0\npublic class MovedGraph { public int Version = 2; public string Tag = \"v2\"; }\n");
        WriteFile(unityDir, "Assets/Scripts/Assembly-CSharp/SharedEdit.cs",
            "public class SharedEdit\n{\n    public int Top = 1;\n    public int Middle = 0;\n    public int Bottom = 42;\n}\n");
        WriteFile(unityDir, "Assets/Shader/Water.shader",
            "Shader \"Custom/Water\" { /* DummyShader v2 with extra property */ }\n");
        File.Delete(Path.Combine(unityDir, "Assets/Obsolete/OldProp.prefab"));
        File.Delete(Path.Combine(unityDir, "Assets/Obsolete/OldProp.prefab.meta"));
        Directory.Delete(Path.Combine(unityDir, "Assets/Obsolete"));
        File.Delete(Path.Combine(unityDir, "Assets/Obsolete.meta"));
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "sfm/upstream: TestGame 1.1.0");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.1.0", "-m", "sfm/upstream-v1.1.0");
        var upstreamV11Sha = (await RunGitAsync(unityDir, "rev-parse", "HEAD")).Trim();
        await RunGitAsync(unityDir, "checkout", "main");

        // Untracked scratch file on main must not block upgrade or get staged
        WriteFile(unityDir, "scratch.notes.txt", "wip\n");

        var upgRes = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.True(upgRes.ExitCode == 0, $"Upgrade failed: {upgRes.StandardError}\n{upgRes.StandardOutput}");

        var json = JsonNode.Parse(upgRes.StandardOutput)!.AsObject();
        Assert.Equal("sfm/upstream-v1.0.0", json["fromRef"]?.GetValue<string>());
        Assert.Equal("sfm/upstream-v1.1.0", json["toRef"]?.GetValue<string>());
        Assert.True(json["mergeHeadWritten"]!.GetValue<bool>());
        Assert.Equal(1, json["unchangedAssets"]!.GetValue<int>());
        Assert.Equal(1, json["fastForwarded"]!.GetValue<int>());
        Assert.Equal(1, json["merged3Way"]!.GetValue<int>());
        Assert.Equal(1, json["deleted"]!.GetValue<int>());
        Assert.Empty(json["conflicts"]!.AsArray());
        Assert.Single(json["protectedShaders"]!.AsArray());

        Assert.False(File.Exists(Path.Combine(unityDir, "Assets/Scripts/Assembly-CSharp/MovedGraph.cs")));
        Assert.Contains("Version = 2", File.ReadAllText(Path.Combine(unityDir, "Assets/Scripts/Cinematics/MovedGraph.cs")));

        var mergedShared = File.ReadAllText(Path.Combine(unityDir, "Assets/Scripts/Assembly-CSharp/SharedEdit.cs"));
        Assert.Contains("Top = 99;", mergedShared);
        Assert.Contains("Bottom = 42;", mergedShared);

        var shaderText = File.ReadAllText(Path.Combine(unityDir, "Assets/Shader/Water.shader"));
        Assert.Contains("Real HLSL", shaderText);
        Assert.DoesNotContain("DummyShader", shaderText);

        Assert.False(File.Exists(Path.Combine(unityDir, "Assets/Obsolete/OldProp.prefab")));
        Assert.False(Directory.Exists(Path.Combine(unityDir, "Assets/Obsolete")));
        Assert.False(File.Exists(Path.Combine(unityDir, "Assets/Obsolete.meta")));

        // Re-running while MERGE_HEAD is uncommitted must refuse
        var duplicateWhileMerging = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.NotEqual(0, duplicateWhileMerging.ExitCode);

        // Standard git commit finalizes the 2-parent merge without including untracked files
        await RunGitAsync(unityDir, "commit", "--no-edit");
        var parentsLine = (await RunGitAsync(unityDir, "rev-list", "--parents", "-n", "1", "HEAD")).Trim().Split(' ');
        Assert.Equal(3, parentsLine.Length);
        Assert.Equal(upstreamV11Sha, parentsLine[2]);

        var untrackedCheck = await RunGitAsync(unityDir, "ls-files", "--", "scratch.notes.txt");
        Assert.Empty(untrackedCheck.Trim());

        // Re-running after commit advances merge-base to sfm/upstream-v1.1.0 -> clean no-op
        var secondRes = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.Equal(0, secondRes.ExitCode);
        var secondJson = JsonNode.Parse(secondRes.StandardOutput)!.AsObject();
        Assert.True(secondJson["noUpstreamChanges"]!.GetValue<bool>());
        Assert.False(secondJson["mergeHeadWritten"]!.GetValue<bool>());

        // Now test a 3-way conflict + clean fast-forward together: clean file at stage 0, conflict at stages 1/2/3
        WriteFile(unityDir, "Assets/Scripts/Assembly-CSharp/SharedEdit.cs",
            "public class SharedEdit\n{\n    public int Top = 777;\n    public int Middle = 111;\n    public int Bottom = 42;\n}\n");
        await RunGitAsync(unityDir, "add", "Assets/Scripts/Assembly-CSharp/SharedEdit.cs");
        await RunGitAsync(unityDir, "commit", "-m", "Local edit on Middle");

        await RunGitAsync(unityDir, "checkout", "sfm/upstream");
        WriteFile(unityDir, "Assets/Scripts/Assembly-CSharp/SharedEdit.cs",
            "public class SharedEdit\n{\n    public int Top = 1;\n    public int Middle = 222;\n    public int Bottom = 42;\n}\n");
        WriteFile(unityDir, "Assets/Scripts/Assembly-CSharp/MovedGraph.cs",
            "public class MovedGraph { public int Version = 3; }\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "sfm/upstream: TestGame 1.2.0");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.2.0", "-m", "sfm/upstream-v1.2.0");
        await RunGitAsync(unityDir, "checkout", "main");

        var conflictRes = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.True(conflictRes.ExitCode == 1, $"exit={conflictRes.ExitCode}\n{conflictRes.StandardError}\n{conflictRes.StandardOutput}");

        var unmerged = await RunGitAsync(unityDir, "ls-files", "-u");
        Assert.Contains("Assets/Scripts/Assembly-CSharp/SharedEdit.cs", unmerged);
        Assert.Contains("Version = 3", File.ReadAllText(Path.Combine(unityDir, "Assets/Scripts/Cinematics/MovedGraph.cs")));

        // Git must refuse committing unresolved index stages 1/2/3
        var prematureCommit = await Cli.Wrap("git")
            .WithArguments(["-C", unityDir, "commit", "--no-edit"])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        Assert.NotEqual(0, prematureCommit.ExitCode);
    }

    [Fact]
    public async Task Upgrade_ReplacesUnmodifiedAssetWhenUpstreamRegeneratesGuidAtSamePath()
    {
        var repoRoot = Path.Combine(_tempRoot, "repo-guid-replace");
        var unityDir = Path.Combine(_tempRoot, "unity-guid-replace");
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(unityDir);

        WriteFile(repoRoot, "game.yaml", $$"""
            game:
              name: TestGame
              version: "1.1.0"
              unityVersion: "2022.3.0f1"
              scriptingBackend: mono
            unityProject:
              localDir: "{{unityDir}}"
            """);

        await RunGitAsync(unityDir, "init", "-b", "main");
        await RunGitAsync(unityDir, "config", "user.name", "Test");
        await RunGitAsync(unityDir, "config", "user.email", "test@local");

        WriteAssetWithMeta(unityDir, "Assets/Scripts/PlainData.cs", "public class PlainData { public int V = 1; }\n", "11111111111111111111111111111111");
        WriteAssetWithMeta(unityDir, "Assets/Scripts/EditedData.cs", "public class EditedData { public int V = 1; }\n", "22222222222222222222222222222222");
        WriteFolderMeta(unityDir, "Assets/Scripts", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.0.0");
        await RunGitAsync(unityDir, "branch", "sfm/upstream");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.0.0", "-m", "sfm/upstream-v1.0.0");

        // Local branch edits only EditedData.cs; PlainData.cs stays untouched
        WriteFile(unityDir, "Assets/Scripts/EditedData.cs", "public class EditedData { public int V = 99; }\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "Local edit on EditedData");

        // Upstream regenerates GUIDs for both scripts at the exact same paths
        await RunGitAsync(unityDir, "checkout", "sfm/upstream");
        WriteAssetWithMeta(unityDir, "Assets/Scripts/PlainData.cs", "public class PlainData { public int V = 2; }\n", "33333333333333333333333333333333");
        WriteAssetWithMeta(unityDir, "Assets/Scripts/EditedData.cs", "public class EditedData { public int V = 2; }\n", "44444444444444444444444444444444");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.1.0");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.1.0", "-m", "sfm/upstream-v1.1.0");
        await RunGitAsync(unityDir, "checkout", "main");

        var res = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.Equal(1, res.ExitCode);

        var json = JsonNode.Parse(res.StandardOutput)!.AsObject();
        var conflicts = json["conflicts"]!.AsArray();
        var onlyConflict = Assert.Single(conflicts)!;
        Assert.Equal("Assets/Scripts/EditedData.cs", onlyConflict["path"]!.GetValue<string>());
        Assert.Equal("pathCollision", onlyConflict["kind"]!.GetValue<string>());

        Assert.Contains("V = 2", File.ReadAllText(Path.Combine(unityDir, "Assets/Scripts/PlainData.cs")));
        Assert.Contains("33333333333333333333333333333333", File.ReadAllText(Path.Combine(unityDir, "Assets/Scripts/PlainData.cs.meta")));
    }

    [Fact]
    public async Task Upgrade_SmudgesLfsYamlAssetsForFastForwardAnd3WayMergeAndStagesViaCleanFilter()
    {
        var repoRoot = Path.Combine(_tempRoot, "repo-lfs-merge");
        var unityDir = Path.Combine(_tempRoot, "unity-lfs-merge");
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(unityDir);

        WriteFile(repoRoot, "game.yaml", $$"""
            game:
              name: TestGame
              version: "1.1.0"
              unityVersion: "2022.3.0f1"
              scriptingBackend: mono
            unityProject:
              localDir: "{{unityDir}}"
            """);

        await RunGitAsync(unityDir, "init", "-b", "main");
        await RunGitAsync(unityDir, "config", "user.name", "Test");
        await RunGitAsync(unityDir, "config", "user.email", "test@local");
        await RunGitAsync(unityDir, "lfs", "install", "--local");

        const string unchangedBaseYaml = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Unchanged\n  value: 1\n";
        const string concurrentBaseYaml = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Concurrent\n  top: 1\n  middle: 0\n  bottom: 1\n";

        // Base commit (sfm/upstream-v1.0.0) stores .asset files as plain YAML without LFS.
        WriteAssetWithMeta(unityDir, "Assets/MonoBehaviour/Unchanged.asset", unchangedBaseYaml, "11111111111111111111111111111111");
        WriteAssetWithMeta(unityDir, "Assets/MonoBehaviour/Concurrent.asset", concurrentBaseYaml, "22222222222222222222222222222222");
        WriteFolderMeta(unityDir, "Assets/MonoBehaviour", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.0.0 plain YAML");
        await RunGitAsync(unityDir, "branch", "sfm/upstream");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.0.0", "-m", "sfm/upstream-v1.0.0");

        // On main: enable Git LFS for *.asset, reorganize Unchanged.asset without editing content,
        // and concurrently edit top field of Concurrent.asset.
        WriteFile(unityDir, ".gitattributes", "*.asset filter=lfs diff=lfs merge=lfs -text\n");
        Directory.CreateDirectory(Path.Combine(unityDir, "Assets", "Game", "Data"));
        WriteFolderMeta(unityDir, "Assets/Game", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        WriteFolderMeta(unityDir, "Assets/Game/Data", "cccccccccccccccccccccccccccccccc");
        File.Move(
            Path.Combine(unityDir, "Assets/MonoBehaviour/Unchanged.asset"),
            Path.Combine(unityDir, "Assets/Game/Data/Unchanged.asset"));
        File.Move(
            Path.Combine(unityDir, "Assets/MonoBehaviour/Unchanged.asset.meta"),
            Path.Combine(unityDir, "Assets/Game/Data/Unchanged.asset.meta"));
        WriteFile(unityDir, "Assets/MonoBehaviour/Concurrent.asset",
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Concurrent\n  top: 99\n  middle: 0\n  bottom: 1\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "add", "--renormalize", ".");
        await RunGitAsync(unityDir, "commit", "-m", "Track assets in LFS and edit top");

        // Confirm HEAD stores both .asset files as LFS pointers.
        var headUnchangedBlob = await RunGitAsync(unityDir, "show", "HEAD:Assets/Game/Data/Unchanged.asset");
        var headConcurrentBlob = await RunGitAsync(unityDir, "show", "HEAD:Assets/MonoBehaviour/Concurrent.asset");
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", headUnchangedBlob);
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", headConcurrentBlob);

        // On sfm/upstream: update both assets as plain YAML (no LFS).
        await RunGitAsync(unityDir, "checkout", "sfm/upstream");
        WriteFile(unityDir, "Assets/MonoBehaviour/Unchanged.asset",
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Unchanged\n  value: 2\n");
        WriteFile(unityDir, "Assets/MonoBehaviour/Concurrent.asset",
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Concurrent\n  top: 1\n  middle: 0\n  bottom: 42\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.1.0 plain YAML updates");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.1.0", "-m", "sfm/upstream-v1.1.0");
        await RunGitAsync(unityDir, "checkout", "main");

        var upgRes = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.True(upgRes.ExitCode == 0, $"Upgrade failed: {upgRes.StandardError}\n{upgRes.StandardOutput}");

        var json = JsonNode.Parse(upgRes.StandardOutput)!.AsObject();
        Assert.Empty(json["conflicts"]!.AsArray());
        Assert.Equal(1, json["fastForwarded"]!.GetValue<int>());
        Assert.Equal(1, json["merged3Way"]!.GetValue<int>());

        var diskUnchanged = File.ReadAllText(Path.Combine(unityDir, "Assets/Game/Data/Unchanged.asset"));
        Assert.Contains("value: 2", diskUnchanged);

        var diskConcurrent = File.ReadAllText(Path.Combine(unityDir, "Assets/MonoBehaviour/Concurrent.asset"));
        Assert.Contains("top: 99", diskConcurrent);
        Assert.Contains("bottom: 42", diskConcurrent);

        // Both staged index entries must be LFS pointers (staged through .gitattributes clean filter).
        var stagedUnchanged = await RunGitAsync(unityDir, "show", ":Assets/Game/Data/Unchanged.asset");
        var stagedConcurrent = await RunGitAsync(unityDir, "show", ":Assets/MonoBehaviour/Concurrent.asset");
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", stagedUnchanged);
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", stagedConcurrent);
    }

    [Fact]
    public async Task Upgrade_PreservesReorganizedPathAcrossUpstreamGuidSubdirMoveAndEmitsNoEmptyLegacyFolderMeta()
    {
        var repoRoot = Path.Combine(_tempRoot, "repo-reorg-meta");
        var unityDir = Path.Combine(_tempRoot, "unity-reorg-meta");
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(unityDir);

        WriteFile(repoRoot, "game.yaml", $$"""
            game:
              name: TestGame
              version: "1.1.0"
              unityVersion: "2022.3.0f1"
              scriptingBackend: mono
            unityProject:
              localDir: "{{unityDir}}"
            """);

        await RunGitAsync(unityDir, "init", "-b", "main");
        await RunGitAsync(unityDir, "config", "user.name", "Test");
        await RunGitAsync(unityDir, "config", "user.email", "test@local");

        WriteAssetWithMeta(unityDir, "Assets/Shader/Hole.shader",
            "Shader \"Custom/Hole\" { SubShader { Pass { /* v1 */ } } }\n",
            "11111111111111111111111111111111");
        WriteFolderMeta(unityDir, "Assets/Shader", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.0.0");
        await RunGitAsync(unityDir, "branch", "sfm/upstream");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.0.0", "-m", "sfm/upstream-v1.0.0");

        // Reorganize out of Assets/Shader/ into Assets/Game/Shaders/ and delete legacy folder + meta.
        Directory.CreateDirectory(Path.Combine(unityDir, "Assets", "Game", "Shaders"));
        WriteFolderMeta(unityDir, "Assets/Game", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        WriteFolderMeta(unityDir, "Assets/Game/Shaders", "cccccccccccccccccccccccccccccccc");
        File.Move(
            Path.Combine(unityDir, "Assets/Shader/Hole.shader"),
            Path.Combine(unityDir, "Assets/Game/Shaders/Hole.shader"));
        File.Move(
            Path.Combine(unityDir, "Assets/Shader/Hole.shader.meta"),
            Path.Combine(unityDir, "Assets/Game/Shaders/Hole.shader.meta"));
        Directory.Delete(Path.Combine(unityDir, "Assets/Shader"));
        File.Delete(Path.Combine(unityDir, "Assets/Shader.meta"));
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "Reorganize shaders into Assets/Game/Shaders");

        // Upstream moves the same GUID into <guid8>/ subdir and includes an orphan legacy folder .meta (missing folderAsset: yes).
        await RunGitAsync(unityDir, "checkout", "sfm/upstream");
        Directory.CreateDirectory(Path.Combine(unityDir, "Assets", "Shader", "11111111"));
        WriteFolderMeta(unityDir, "Assets/Shader/11111111", "dddddddddddddddddddddddddddddddd");
        File.Delete(Path.Combine(unityDir, "Assets/Shader/Hole.shader"));
        File.Delete(Path.Combine(unityDir, "Assets/Shader/Hole.shader.meta"));
        WriteAssetWithMeta(unityDir, "Assets/Shader/11111111/Hole.shader",
            "Shader \"Custom/Hole\" { SubShader { Pass { /* v2 */ } } }\n",
            "11111111111111111111111111111111");
        WriteFile(unityDir, "Assets/GameObject.meta", "fileFormatVersion: 2\nguid: eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.1.0 with guid8 subdir");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.1.0", "-m", "sfm/upstream-v1.1.0");
        await RunGitAsync(unityDir, "checkout", "main");

        var upgRes = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.True(upgRes.ExitCode == 0, $"Upgrade failed: {upgRes.StandardError}\n{upgRes.StandardOutput}");

        var json = JsonNode.Parse(upgRes.StandardOutput)!.AsObject();
        Assert.Empty(json["conflicts"]!.AsArray());
        Assert.Equal(1, json["fastForwarded"]!.GetValue<int>());

        Assert.Contains("/* v2 */", File.ReadAllText(Path.Combine(unityDir, "Assets/Game/Shaders/Hole.shader")));
        Assert.False(Directory.Exists(Path.Combine(unityDir, "Assets/Shader")));
        Assert.False(File.Exists(Path.Combine(unityDir, "Assets/Shader.meta")));
        Assert.False(File.Exists(Path.Combine(unityDir, "Assets/GameObject.meta")));

        var stagedFiles = await RunGitAsync(unityDir, "diff", "--cached", "--name-only");
        Assert.Equal("Assets/Game/Shaders/Hole.shader", stagedFiles.Trim());
    }

    [Fact]
    public async Task Upgrade_LfsPathCollisionAndAddAddConflictPreserveSmudgedWorkingTreeFiles()
    {
        var repoRoot = Path.Combine(_tempRoot, "repo-lfs-collision");
        var unityDir = Path.Combine(_tempRoot, "unity-lfs-collision");
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(unityDir);

        WriteFile(repoRoot, "game.yaml", $$"""
            game:
              name: TestGame
              version: "1.1.0"
              unityVersion: "2022.3.0f1"
              scriptingBackend: mono
            unityProject:
              localDir: "{{unityDir}}"
            """);

        await RunGitAsync(unityDir, "init", "-b", "main");
        await RunGitAsync(unityDir, "config", "user.name", "Test");
        await RunGitAsync(unityDir, "config", "user.email", "test@local");
        await RunGitAsync(unityDir, "lfs", "install", "--local");

        WriteFile(unityDir, ".gitattributes", "*.asset filter=lfs diff=lfs merge=lfs -text\n*.bin filter=lfs diff=lfs merge=lfs -text\n");
        WriteAssetWithMeta(unityDir, "Assets/Data/Base.asset", "base-content\n", "11111111111111111111111111111111");
        WriteFolderMeta(unityDir, "Assets/Data", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.0.0");
        await RunGitAsync(unityDir, "branch", "sfm/upstream");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.0.0", "-m", "sfm/upstream-v1.0.0");

        const string mainAssetPayload = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: MainVersion\n  payload: full-smudged-main-asset-content\n";
        const string mainBinPayload = "FULL_SMUDGED_BINARY_PAYLOAD_FROM_MAIN_BRANCH_0123456789\n";

        // On main: add a GUID-tracked LFS asset and a non-GUID LFS file.
        WriteAssetWithMeta(unityDir, "Assets/Data/Collide.asset", mainAssetPayload, "22222222222222222222222222222222");
        WriteFile(unityDir, "Extra/AddAdd.bin", mainBinPayload);
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "Main adds LFS files");

        // Confirm HEAD stores both as LFS pointers.
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", await RunGitAsync(unityDir, "show", "HEAD:Assets/Data/Collide.asset"));
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", await RunGitAsync(unityDir, "show", "HEAD:Extra/AddAdd.bin"));

        // On sfm/upstream: add different files at the exact same paths (different GUID for Collide.asset).
        await RunGitAsync(unityDir, "checkout", "sfm/upstream");
        WriteAssetWithMeta(unityDir, "Assets/Data/Collide.asset", "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: UpstreamVersion\n", "33333333333333333333333333333333");
        WriteFile(unityDir, "Extra/AddAdd.bin", "UPSTREAM_DIFFERENT_BINARY_PAYLOAD\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.1.0 conflicting additions");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.1.0", "-m", "sfm/upstream-v1.1.0");
        await RunGitAsync(unityDir, "checkout", "main");

        var upgRes = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.Equal(1, upgRes.ExitCode);

        var json = JsonNode.Parse(upgRes.StandardOutput)!.AsObject();
        var conflicts = json["conflicts"]!.AsArray();
        Assert.Equal(2, conflicts.Count);
        Assert.Contains(conflicts, c => c!["path"]!.GetValue<string>() == "Assets/Data/Collide.asset" && c["kind"]!.GetValue<string>() == "pathCollision");
        Assert.Contains(conflicts, c => c!["path"]!.GetValue<string>() == "Extra/AddAdd.bin" && c["kind"]!.GetValue<string>() == "addAddConflict");

        // CRITICAL (R1 C2): disk MUST retain the full smudged working-tree payloads, NOT 130-byte LFS pointers!
        var diskAsset = File.ReadAllText(Path.Combine(unityDir, "Assets/Data/Collide.asset"));
        var diskBin = File.ReadAllText(Path.Combine(unityDir, "Extra/AddAdd.bin"));
        Assert.Equal(mainAssetPayload, diskAsset);
        Assert.Equal(mainBinPayload, diskBin);
        Assert.DoesNotContain("version https://git-lfs.github.com/spec/v1", diskAsset);
        Assert.DoesNotContain("version https://git-lfs.github.com/spec/v1", diskBin);

        var unmerged = await RunGitAsync(unityDir, "ls-files", "-u");
        Assert.Contains("Assets/Data/Collide.asset", unmerged);
        Assert.Contains("Extra/AddAdd.bin", unmerged);
    }

    [Fact]
    public async Task Upgrade_MixedLfsAndPlainConflictUsesUniformYamlIndexStagesAndHandlesNonAsciiPaths()
    {
        var repoRoot = Path.Combine(_tempRoot, "repo-lfs-mixed-conflict");
        var unityDir = Path.Combine(_tempRoot, "unity-lfs-mixed-conflict");
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(unityDir);

        WriteFile(repoRoot, "game.yaml", $$"""
            game:
              name: TestGame
              version: "1.1.0"
              unityVersion: "2022.3.0f1"
              scriptingBackend: mono
            unityProject:
              localDir: "{{unityDir}}"
            """);

        await RunGitAsync(unityDir, "init", "-b", "main");
        await RunGitAsync(unityDir, "config", "user.name", "Test");
        await RunGitAsync(unityDir, "config", "user.email", "test@local");
        await RunGitAsync(unityDir, "lfs", "install", "--local");

        const string baseYaml = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Shared\n  value: 1\n";
        const string nonAsciiPath = "Assets/Data/日本語データ.asset";

        WriteAssetWithMeta(unityDir, "Assets/Data/Shared.asset", baseYaml, "11111111111111111111111111111111");
        WriteAssetWithMeta(unityDir, nonAsciiPath, "non-ascii-v1\n", "22222222222222222222222222222222");
        WriteFolderMeta(unityDir, "Assets/Data", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.0.0 plain YAML");
        await RunGitAsync(unityDir, "branch", "sfm/upstream");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.0.0", "-m", "sfm/upstream-v1.0.0");

        // On main: track *.asset in LFS and edit value -> 100 (conflicting with upstream value -> 200).
        WriteFile(unityDir, ".gitattributes", "*.asset filter=lfs diff=lfs merge=lfs -text\n");
        WriteFile(unityDir, "Assets/Data/Shared.asset",
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Shared\n  value: 100\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "add", "--renormalize", ".");
        await RunGitAsync(unityDir, "commit", "-m", "Track assets in LFS and edit Shared");

        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", await RunGitAsync(unityDir, "show", "HEAD:Assets/Data/Shared.asset"));

        // On sfm/upstream: plain YAML edits on both Shared.asset and the non-ASCII asset.
        await RunGitAsync(unityDir, "checkout", "sfm/upstream");
        WriteFile(unityDir, "Assets/Data/Shared.asset",
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Shared\n  value: 200\n");
        WriteFile(unityDir, nonAsciiPath, "non-ascii-v2\n");
        await RunGitAsync(unityDir, "add", "-A");
        await RunGitAsync(unityDir, "commit", "-m", "v1.1.0 upstream edits");
        await RunGitAsync(unityDir, "tag", "-a", "sfm/upstream-v1.1.0", "-m", "sfm/upstream-v1.1.0");
        await RunGitAsync(unityDir, "checkout", "main");

        var upgRes = await RunToolAsync("unity", "upgrade", "--repo-root", repoRoot);
        Assert.Equal(1, upgRes.ExitCode);

        // Non-ASCII path must fast-forward cleanly and get renormalized into LFS!
        Assert.Equal("non-ascii-v2\n", File.ReadAllText(Path.Combine(unityDir, nonAsciiPath)));
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", await RunGitAsync(unityDir, "show", $":{nonAsciiPath}"));

        // Conflicting Shared.asset must have uniform YAML text across stages :1:, :2:, :3: (NO LFS pointer in :2:!).
        var stage1 = await RunGitAsync(unityDir, "show", ":1:Assets/Data/Shared.asset");
        var stage2 = await RunGitAsync(unityDir, "show", ":2:Assets/Data/Shared.asset");
        var stage3 = await RunGitAsync(unityDir, "show", ":3:Assets/Data/Shared.asset");
        Assert.Contains("value: 1", stage1);
        Assert.Contains("value: 100", stage2);
        Assert.Contains("value: 200", stage3);
        Assert.DoesNotContain("version https://git-lfs.github.com/spec/v1", stage2);
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    private static void WriteAssetWithMeta(string root, string relAssetPath, string content, string guid)
    {
        WriteFile(root, relAssetPath, content);
        WriteFile(root, $"{relAssetPath}.meta", $"fileFormatVersion: 2\nguid: {guid}\n");
    }

    private static void WriteFolderMeta(string root, string relFolderPath, string guid) =>
        WriteFile(root, $"{relFolderPath}.meta", $"fileFormatVersion: 2\nguid: {guid}\nfolderAsset: yes\n");

    private static async Task<string> RunGitAsync(string repoDir, params string[] args)
    {
        var res = await Cli.Wrap("git")
            .WithArguments(["-C", repoDir, .. args])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        Assert.True(res.ExitCode == 0, $"git {string.Join(' ', args)} failed: {res.StandardError}");
        return res.StandardOutput;
    }

    private static async Task<BufferedCommandResult> RunToolAsync(params string[] args)
    {
        var dllPath = typeof(Program).Assembly.Location;
        return await Cli.Wrap("dotnet")
            .WithArguments([dllPath, .. args])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
    }
}
