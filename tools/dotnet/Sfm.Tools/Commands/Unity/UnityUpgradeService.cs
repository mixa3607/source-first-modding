using System.Diagnostics;
using System.Text;
using CliWrap;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Lfs;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Commands.Unity;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UpgradeConflict(
    string Path,
    string Kind,
    string Message);

internal sealed record UnityUpgradeOptions(
    string? RepoRootOrStartPath,
    string? TargetDirOverride,
    string? FromRef,
    string ToRef,
    bool DryRun);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityUpgradeSummary(
    string TargetDir,
    string WorkBranch,
    string FromRef,
    string ToRef,
    string BaseCommit,
    string TargetCommit,
    bool DryRun,
    bool NoUpstreamChanges,
    bool MergeHeadWritten,
    int UnchangedAssets,
    int FastForwarded,
    int Added,
    int Deleted,
    int Merged3Way,
    List<string> MergedFiles,
    List<string> ProtectedShaders,
    List<string> DeletedUpstreamModifiedLocally,
    List<string> SkippedDeletedLocally,
    List<UpgradeConflict> Conflicts,
    long DurationMs)
{
    public static UnityUpgradeSummary Empty(
        string targetDir,
        string workBranch,
        string fromRef,
        string toRef,
        string baseCommit,
        string targetCommit,
        bool dryRun,
        long durationMs) =>
        new(
            TargetDir: targetDir,
            WorkBranch: workBranch,
            FromRef: fromRef,
            ToRef: toRef,
            BaseCommit: baseCommit,
            TargetCommit: targetCommit,
            DryRun: dryRun,
            NoUpstreamChanges: true,
            MergeHeadWritten: false,
            UnchangedAssets: 0,
            FastForwarded: 0,
            Added: 0,
            Deleted: 0,
            Merged3Way: 0,
            MergedFiles: [],
            ProtectedShaders: [],
            DeletedUpstreamModifiedLocally: [],
            SkippedDeletedLocally: [],
            Conflicts: [],
            DurationMs: durationMs);
}

internal sealed class UnityUpgradeService(
    RepoConfigService configService,
    UnityProjectFixesService fixes,
    ILogger<UnityUpgradeService> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly UnityProjectFixesService _fixes = fixes;
    private readonly ILogger<UnityUpgradeService> _logger = logger;

    public async Task<UnityUpgradeSummary> RunAsync(
        UnityUpgradeOptions options,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var targetDir = await ResolveTargetDirAsync(options, cancellationToken);
        if (!Directory.Exists(targetDir))
            throw new DirectoryNotFoundException($"Target Unity project directory does not exist: '{targetDir}'.");

        var git = await GitRepoClient.CreateAsync(targetDir, cancellationToken);
        if (await git.TryRevParseAsync(["--git-dir"], cancellationToken) is null)
            throw new InvalidOperationException($"Target Unity project is not a Git repository: '{targetDir}'.");

        var dryRun = options.DryRun;
        if (!dryRun)
            await git.RunAsync(["config", "core.longpaths", "true"], cancellationToken: cancellationToken);

        var workBranch = await git.TryGetCurrentBranchAsync(cancellationToken) ?? "HEAD";
        var requestedToRef = options.ToRef.Trim();
        var targetCommit = await git.TryRevParseCommitAsync(requestedToRef, cancellationToken)
            ?? throw new InvalidOperationException($"Git ref '{requestedToRef}' passed to --to does not resolve to a commit in '{targetDir}'.");

        var mergeHeadPath = await git.ResolveGitPathAsync(targetDir, "MERGE_HEAD", cancellationToken);
        var mergeMsgPath = await git.ResolveGitPathAsync(targetDir, "MERGE_MSG", cancellationToken);

        if (!dryRun)
        {
            if (string.Equals(workBranch, requestedToRef, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Target Unity repository is checked out on '{requestedToRef}'. Check out your working branch first.");
            }

            if (File.Exists(Path.Combine(targetDir, "Temp", "UnityLockfile")))
            {
                throw new InvalidOperationException(
                    $"Unity Editor appears to be open for '{targetDir}' (Temp/UnityLockfile exists). Close Unity Editor before upgrading.");
            }

            if (File.Exists(mergeHeadPath))
            {
                throw new InvalidOperationException(
                    $"An unfinished merge already exists in '{targetDir}' (MERGE_HEAD present). Commit or abort it first.");
            }

            var trackedDirty = (await git.RunAsync(["status", "--porcelain", "--untracked-files=no"], cancellationToken: cancellationToken)).Trim();
            if (!string.IsNullOrEmpty(trackedDirty))
            {
                throw new InvalidOperationException(
                    $"Working tree in '{targetDir}' has uncommitted tracked changes. Commit or stash them before running 'unity upgrade'.");
            }
        }

        var workHeadCommit = await git.RevParseCommitAsync("HEAD", cancellationToken);
        var resolvedToRef = await TryDescribeUpstreamTagAsync(git, targetCommit, cancellationToken) ?? requestedToRef;

        string resolvedFromRef;
        string baseCommit;
        if (!string.IsNullOrWhiteSpace(options.FromRef))
        {
            resolvedFromRef = options.FromRef.Trim();
            baseCommit = await git.TryRevParseCommitAsync(resolvedFromRef, cancellationToken)
                ?? throw new InvalidOperationException($"Git ref '{resolvedFromRef}' passed to --from does not resolve to a commit.");
        }
        else
        {
            baseCommit = await git.MergeBaseAsync(workHeadCommit, targetCommit, cancellationToken)
                ?? throw new InvalidOperationException(
                    $"Could not find a common merge-base between '{workBranch}' and '{resolvedToRef}'. Pass --from <ref> explicitly.");
            resolvedFromRef = await TryDescribeUpstreamTagAsync(git, baseCommit, cancellationToken)
                ?? ShortSha(baseCommit, 12);
        }

        if (string.Equals(baseCommit, targetCommit, StringComparison.Ordinal))
        {
            return UnityUpgradeSummary.Empty(
                targetDir, workBranch, resolvedFromRef, resolvedToRef, baseCommit, targetCommit, dryRun, sw.ElapsedMilliseconds);
        }

        var ignoreCase = string.Equals(await git.TryGetConfigAsync("core.ignorecase", cancellationToken), "true", StringComparison.OrdinalIgnoreCase);
        var pathComparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var baseTree = await LsTreeAsync(git, baseCommit, pathComparer, cancellationToken);
        var nextTree = await LsTreeAsync(git, targetCommit, pathComparer, cancellationToken);
        var mainTree = await LsTreeAsync(git, workHeadCommit, pathComparer, cancellationToken);

        var baseGuids = await BuildGuidIndexAsync(git, baseCommit, pathComparer, cancellationToken);
        var nextGuids = await BuildGuidIndexAsync(git, targetCommit, pathComparer, cancellationToken);
        var mainGuids = await BuildGuidIndexAsync(git, workHeadCommit, pathComparer, cancellationToken);

        var state = new ProjectionState(pathComparer);
        var allGuids = new HashSet<string>(baseGuids.AssetPathByFileGuid.Keys, StringComparer.Ordinal);
        allGuids.UnionWith(nextGuids.AssetPathByFileGuid.Keys);

        var orderedGuids = allGuids
            .OrderBy(g => nextGuids.AssetPathByFileGuid.TryGetValue(g, out var np) ? np : baseGuids.AssetPathByFileGuid[g], StringComparer.Ordinal)
            .ToList();

        var deletedGuids = new List<(string Guid, AssetUnit BaseUnit)>();
        var keptGuids = new List<(string Guid, AssetUnit BaseUnit, AssetUnit NextUnit)>();
        var addedGuids = new List<(string Guid, AssetUnit NextUnit)>();

        foreach (var guid in orderedGuids)
        {
            var inBase = baseGuids.TryGetUnit(guid, baseTree, out var baseU);
            var inNext = nextGuids.TryGetUnit(guid, nextTree, out var nextU);

            if (inBase && inNext)
                keptGuids.Add((guid, baseU, nextU));
            else if (inNext)
                addedGuids.Add((guid, nextU));
            else if (inBase)
                deletedGuids.Add((guid, baseU));
        }

        // Pass 1: deletions populate PathsToRemove first so replaced/moved assets at vacated paths do not false-collide.
        foreach (var (guid, baseU) in deletedGuids)
        {
            if (!mainGuids.TryGetUnit(guid, mainTree, out var mainU))
                continue;

            if (string.Equals(mainU.AssetBlob?.Oid, baseU.AssetBlob?.Oid, StringComparison.Ordinal) &&
                string.Equals(mainU.MetaBlob.Oid, baseU.MetaBlob.Oid, StringComparison.Ordinal))
            {
                state.PathsToRemove.Add(mainU.AssetPath);
                state.PathsToRemove.Add(mainU.MetaPath);
                state.DeletedCount++;
            }
            else
            {
                state.DeletedModifiedLocally.Add(mainU.AssetPath);
            }
        }

        // Pass 2: updates and upstream moves.
        foreach (var (guid, baseU, nextU) in keptGuids)
        {
            var assetChanged = !string.Equals(baseU.AssetBlob?.Oid, nextU.AssetBlob?.Oid, StringComparison.Ordinal);
            var metaChanged = !string.Equals(baseU.MetaBlob.Oid, nextU.MetaBlob.Oid, StringComparison.Ordinal);
            var pathChanged = !pathComparer.Equals(baseU.AssetPath, nextU.AssetPath);

            if (!assetChanged && !metaChanged && !pathChanged)
            {
                state.UnchangedAssets++;
                continue;
            }

            if (!mainGuids.TryGetUnit(guid, mainTree, out var mainU))
            {
                state.SkippedDeletedLocally.Add(nextU.AssetPath);
                continue;
            }

            var destAssetPath = mainU.AssetPath;
            if (pathChanged && pathComparer.Equals(mainU.AssetPath, baseU.AssetPath))
            {
                if (mainTree.ContainsKey(nextU.AssetPath) && !state.PathsToRemove.Contains(nextU.AssetPath))
                {
                    state.Conflicts.Add(new UpgradeConflict(
                        nextU.AssetPath,
                        "pathCollision",
                        $"Upstream moved '{baseU.AssetPath}' -> '{nextU.AssetPath}' (guid {guid}), but working branch already has another file there."));
                    continue;
                }

                destAssetPath = nextU.AssetPath;
                state.PathsToRemove.Add(mainU.AssetPath);
                state.PathsToRemove.Add(mainU.MetaPath);
            }

            var movedDest = !pathComparer.Equals(destAssetPath, mainU.AssetPath);
            if (nextU.AssetBlob is { } nextAssetBlob)
            {
                await ProjectBlob3WayAsync(
                    git, state, destAssetPath, baseU.AssetBlob, nextAssetBlob, mainU.AssetBlob,
                    movedDest, trackCounts: true, isMeta: false,
                    protectShader: destAssetPath.EndsWith(".shader", StringComparison.OrdinalIgnoreCase),
                    cancellationToken);
            }

            await ProjectBlob3WayAsync(
                git, state, $"{destAssetPath}.meta", baseU.MetaBlob, nextU.MetaBlob, mainU.MetaBlob,
                movedDest, trackCounts: false, isMeta: true, protectShader: false, cancellationToken);
        }

        // Pass 3: additions (paths vacated by unmodified deletions or moves can be occupied cleanly).
        foreach (var (guid, nextU) in addedGuids)
        {
            if (mainGuids.AssetPathByFileGuid.ContainsKey(guid))
                continue;

            if (mainTree.TryGetValue(nextU.AssetPath, out var existingMain) && !state.PathsToRemove.Contains(nextU.AssetPath))
            {
                state.ConflictDiskWrites[nextU.AssetPath] = await git.RunBinaryAsync(["cat-file", "blob", existingMain.Oid], cancellationToken: cancellationToken);
                state.ConflictStages[nextU.AssetPath] = new ConflictIndexStages(null, existingMain, nextU.AssetBlob ?? nextU.MetaBlob);
                state.Conflicts.Add(new UpgradeConflict(
                    nextU.AssetPath,
                    "pathCollision",
                    $"Upstream added '{nextU.AssetPath}' (guid {guid}), but working branch already has a different file at that path."));
                continue;
            }

            if (nextU.AssetBlob is { } nextAssetBlob)
                state.FastForwardBlobs[nextU.AssetPath] = nextAssetBlob;
            state.FastForwardBlobs[nextU.MetaPath] = nextU.MetaBlob;
            state.AddedCount++;
        }

        var nonGuidPaths = new HashSet<string>(pathComparer);
        foreach (var path in baseTree.Keys)
        {
            if (!baseGuids.OwnedTreePaths.Contains(path))
                nonGuidPaths.Add(path);
        }

        foreach (var path in nextTree.Keys)
        {
            if (!nextGuids.OwnedTreePaths.Contains(path))
                nonGuidPaths.Add(path);
        }

        foreach (var path in nonGuidPaths.OrderBy(static p => p, StringComparer.Ordinal))
        {
            var hasBase = baseTree.TryGetValue(path, out var baseBlob);
            var hasNext = nextTree.TryGetValue(path, out var nextBlob);
            var hasMain = mainTree.TryGetValue(path, out var mainBlob);

            if (hasBase && hasNext)
            {
                if (string.Equals(baseBlob.Oid, nextBlob.Oid, StringComparison.Ordinal))
                    continue;

                if (!hasMain)
                {
                    state.SkippedDeletedLocally.Add(path);
                    continue;
                }

                await ProjectBlob3WayAsync(
                    git, state, path, baseBlob, nextBlob, mainBlob,
                    movedDest: false, trackCounts: true, isMeta: false, protectShader: false, cancellationToken);
            }
            else if (hasNext)
            {
                if (!hasMain)
                {
                    state.FastForwardBlobs[path] = nextBlob;
                    state.AddedCount++;
                }
                else if (!string.Equals(mainBlob.Oid, nextBlob.Oid, StringComparison.Ordinal))
                {
                    state.ConflictDiskWrites[path] = await git.RunBinaryAsync(["cat-file", "blob", mainBlob.Oid], cancellationToken: cancellationToken);
                    state.ConflictStages[path] = new ConflictIndexStages(null, mainBlob, nextBlob);
                    state.Conflicts.Add(new UpgradeConflict(path, "addAddConflict", $"Both working branch and upstream added '{path}' with different contents."));
                }
            }
            else if (hasMain)
            {
                if (string.Equals(mainBlob.Oid, baseBlob.Oid, StringComparison.Ordinal))
                {
                    state.PathsToRemove.Add(path);
                    state.DeletedCount++;
                }
                else
                {
                    state.DeletedModifiedLocally.Add(path);
                }
            }
        }

        foreach (var writtenPath in state.FastForwardBlobs.Keys.Concat(state.CleanMergedWrites.Keys).Concat(state.ConflictDiskWrites.Keys))
            state.PathsToRemove.Remove(writtenPath);

        if (!dryRun)
        {
            await ApplyWorkingTreeUpdatesAsync(git, targetDir, state, nextTree, nextGuids, mainGuids, cancellationToken);

            var mergeMsg = $"Upgrade Unity project ({resolvedFromRef} -> {resolvedToRef})";
            await File.WriteAllTextAsync(mergeHeadPath, $"{targetCommit}\n", FileOps.Utf8NoBom, cancellationToken);
            await File.WriteAllTextAsync(mergeMsgPath, $"{mergeMsg}\n", FileOps.Utf8NoBom, cancellationToken);

            _logger.LogInformation(
                "Staged GUID-mapped upgrade ({FromRef} -> {ToRef}) on '{WorkBranch}' with MERGE_HEAD={TargetCommit} (conflicts={Conflicts}).",
                resolvedFromRef, resolvedToRef, workBranch, ShortSha(targetCommit), state.Conflicts.Count);
        }

        return new UnityUpgradeSummary(
            TargetDir: targetDir,
            WorkBranch: workBranch,
            FromRef: resolvedFromRef,
            ToRef: resolvedToRef,
            BaseCommit: baseCommit,
            TargetCommit: targetCommit,
            DryRun: dryRun,
            NoUpstreamChanges: false,
            MergeHeadWritten: !dryRun,
            UnchangedAssets: state.UnchangedAssets,
            FastForwarded: state.FastForwardedCount,
            Added: state.AddedCount,
            Deleted: state.DeletedCount,
            Merged3Way: state.Merged3WayCount,
            MergedFiles: state.MergedFiles,
            ProtectedShaders: state.ProtectedShaders,
            DeletedUpstreamModifiedLocally: state.DeletedModifiedLocally,
            SkippedDeletedLocally: state.SkippedDeletedLocally,
            Conflicts: state.Conflicts,
            DurationMs: sw.ElapsedMilliseconds);
    }

    private async Task<string> ResolveTargetDirAsync(UnityUpgradeOptions options, CancellationToken cancellationToken)
    {
        string raw;
        string baseDir;

        if (!string.IsNullOrWhiteSpace(options.TargetDirOverride))
        {
            raw = options.TargetDirOverride.Trim();
            baseDir = Environment.CurrentDirectory;
        }
        else
        {
            var config = _configService.Load(options.RepoRootOrStartPath, new ConfigLoadOptions(Tool: "unity-project-bootstrap"));
            baseDir = config.RepoRoot;
            if (config.TryBind<string>("unityProjectBootstrap.targetDir", out var bootstrapTarget) &&
                !string.IsNullOrWhiteSpace(bootstrapTarget))
            {
                raw = bootstrapTarget.Trim();
            }
            else if (config.TryBind<string>("unityProject.localDir", out var localDir) &&
                     !string.IsNullOrWhiteSpace(localDir))
            {
                raw = localDir.Trim();
            }
            else
            {
                throw new ConfigUsageException(
                    "Missing target Unity project directory. Set unityProject.localDir in game.local.yaml, unityProjectBootstrap.targetDir, or pass --target-dir.");
            }
        }

        if (OperatingSystem.IsLinux() && WslInterop.IsWindowsPath(raw))
            return await WslInterop.ToWslPathAsync(raw, cancellationToken);

        return Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(raw, baseDir);
    }

    private static async Task ProjectBlob3WayAsync(
        GitRepoClient git,
        ProjectionState state,
        string destPath,
        TreeBlob? baseBlob,
        TreeBlob nextBlob,
        TreeBlob? mainBlob,
        bool movedDest,
        bool trackCounts,
        bool isMeta,
        bool protectShader,
        CancellationToken cancellationToken)
    {
        var changedUpstream = !string.Equals(baseBlob?.Oid, nextBlob.Oid, StringComparison.Ordinal);
        if (!changedUpstream)
        {
            if (movedDest && mainBlob is { } existingMain)
                state.FastForwardBlobs[destPath] = existingMain;
            return;
        }

        if (string.Equals(mainBlob?.Oid, nextBlob.Oid, StringComparison.Ordinal))
        {
            if (movedDest)
                state.FastForwardBlobs[destPath] = nextBlob;
            return;
        }

        if (protectShader && mainBlob is { } shaderMain &&
            await ShouldProtectRecoveredShaderAsync(git, shaderMain.Oid, nextBlob.Oid, cancellationToken))
        {
            if (movedDest)
                state.FastForwardBlobs[destPath] = shaderMain;
            state.ProtectedShaders.Add(destPath);
            return;
        }

        if (string.Equals(mainBlob?.Oid, baseBlob?.Oid, StringComparison.Ordinal))
        {
            state.FastForwardBlobs[destPath] = nextBlob;
            if (trackCounts)
                state.FastForwardedCount++;
            return;
        }

        if (mainBlob is not { } oursBlob || baseBlob is not { } ancBlob)
            return;

        var oursBytes = await git.RunBinaryAsync(["cat-file", "blob", oursBlob.Oid], cancellationToken: cancellationToken);
        var baseBytes = await git.RunBinaryAsync(["cat-file", "blob", ancBlob.Oid], cancellationToken: cancellationToken);
        var nextBytes = await git.RunBinaryAsync(["cat-file", "blob", nextBlob.Oid], cancellationToken: cancellationToken);

        if (LooksBinary(oursBytes) || LooksBinary(baseBytes) || LooksBinary(nextBytes))
        {
            if (movedDest)
                state.FastForwardBlobs[destPath] = oursBlob;
            state.ConflictStages[destPath] = new ConflictIndexStages(ancBlob, oursBlob, nextBlob);
            state.Conflicts.Add(new UpgradeConflict(
                destPath,
                "binaryConflict",
                "Binary or LFS asset modified in both working branch and upstream; kept working branch version."));
            return;
        }

        var merged = await GitMergeFile.MergeBytesAsync(oursBytes, baseBytes, nextBytes, destPath, cancellationToken);
        if (merged.Clean)
        {
            state.CleanMergedWrites[destPath] = merged.Content;
            state.MergedFiles.Add(destPath);
            if (trackCounts)
                state.Merged3WayCount++;
        }
        else
        {
            state.ConflictDiskWrites[destPath] = merged.Content;
            state.ConflictStages[destPath] = new ConflictIndexStages(ancBlob, oursBlob, nextBlob);
            state.Conflicts.Add(new UpgradeConflict(
                destPath,
                isMeta ? "metaConflict" : "contentConflict",
                isMeta ? "3-way merge conflict in .meta file." : "3-way text merge conflict."));
        }
    }

    private async Task ApplyWorkingTreeUpdatesAsync(
        GitRepoClient git,
        string targetDir,
        ProjectionState state,
        IReadOnlyDictionary<string, TreeBlob> nextTree,
        GuidIndex nextGuids,
        GuidIndex mainGuids,
        CancellationToken cancellationToken)
    {
        if (state.PathsToRemove.Count > 0)
        {
            foreach (var relPath in state.PathsToRemove)
            {
                var fullPath = Path.Combine(targetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath))
                    File.Delete(fullPath);
            }

            await ForceRemoveFromIndexAsync(git, state.PathsToRemove, cancellationToken);
        }

        var finalFastForwards = new Dictionary<string, TreeBlob>(state.FastForwardBlobs, state.PathComparer);
        var usedFolderGuids = new HashSet<string>(mainGuids.FolderGuidByPath.Values, StringComparer.Ordinal);
        var touchedParentFolders = new HashSet<string>(state.PathComparer);

        foreach (var relPath in state.FastForwardBlobs.Keys.Concat(state.CleanMergedWrites.Keys).Concat(state.ConflictDiskWrites.Keys))
        {
            foreach (var folderRel in EnumerateAssetAncestorDirs(relPath))
            {
                touchedParentFolders.Add(folderRel);
                var folderMetaRel = $"{folderRel}.meta";
                if (!mainGuids.FolderGuidByPath.ContainsKey(folderRel) &&
                    !finalFastForwards.ContainsKey(folderMetaRel) &&
                    nextTree.TryGetValue(folderMetaRel, out var nextFolderMetaBlob) &&
                    nextGuids.FolderGuidByPath.TryGetValue(folderRel, out var nextFolderGuid) &&
                    usedFolderGuids.Add(nextFolderGuid))
                {
                    finalFastForwards[folderMetaRel] = nextFolderMetaBlob;
                }
            }
        }

        if (finalFastForwards.Count > 0)
        {
            var indexInfo = new StringBuilder(finalFastForwards.Count * 96);
            var checkoutPaths = new StringBuilder(finalFastForwards.Count * 48);

            foreach (var (relPath, blob) in finalFastForwards.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                indexInfo.Append(blob.Mode).Append(" blob ").Append(blob.Oid).Append('\t').Append(relPath).Append('\n');
                checkoutPaths.Append(relPath).Append('\0');
            }

            await git.RunAsync(["update-index", "--index-info"], standardInput: indexInfo.ToString(), cancellationToken: cancellationToken);
            await git.RunAsync(["checkout-index", "-f", "-u", "-z", "--stdin"], standardInput: checkoutPaths.ToString(), cancellationToken: cancellationToken);
        }

        foreach (var (relPath, bytes) in state.CleanMergedWrites.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var fullDest = Path.Combine(targetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
            await File.WriteAllBytesAsync(fullDest, bytes, cancellationToken);
        }

        foreach (var (relPath, bytes) in state.ConflictDiskWrites.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var fullDest = Path.Combine(targetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
            await File.WriteAllBytesAsync(fullDest, bytes, cancellationToken);
        }

        var pathsToStageZero = new HashSet<string>(state.CleanMergedWrites.Keys, state.PathComparer);
        foreach (var folderRel in touchedParentFolders.OrderBy(static d => d.Length))
        {
            var fullFolder = Path.Combine(targetDir, folderRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(fullFolder);
            if (_fixes.WriteFolderMetaIfMissing(targetDir, fullFolder, usedFolderGuids))
                pathsToStageZero.Add($"{folderRel}.meta");
        }

        if (pathsToStageZero.Count > 0)
        {
            var addStdin = string.Join('\0', pathsToStageZero.OrderBy(static p => p, StringComparer.Ordinal)) + "\0";
            await git.RunAsync(["update-index", "--add", "--replace", "-z", "--stdin"], standardInput: addStdin, cancellationToken: cancellationToken);
        }

        if (state.ConflictStages.Count > 0)
        {
            var stageInfo = new StringBuilder(state.ConflictStages.Count * 180);
            foreach (var (relPath, stages) in state.ConflictStages.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                stageInfo.Append("0 0000000000000000000000000000000000000000 0\t").Append(relPath).Append('\n');
                if (stages.Base is { } b)
                    stageInfo.Append(b.Mode).Append(' ').Append(b.Oid).Append(" 1\t").Append(relPath).Append('\n');
                if (stages.Ours is { } o)
                    stageInfo.Append(o.Mode).Append(' ').Append(o.Oid).Append(" 2\t").Append(relPath).Append('\n');
                if (stages.Theirs is { } t)
                    stageInfo.Append(t.Mode).Append(' ').Append(t.Oid).Append(" 3\t").Append(relPath).Append('\n');
            }

            await git.RunAsync(["update-index", "--index-info"], standardInput: stageInfo.ToString(), cancellationToken: cancellationToken);
        }

        if (state.PathsToRemove.Count > 0)
            await PruneEmptyAssetFoldersAndMetasAsync(git, targetDir, state.PathsToRemove, cancellationToken);
    }

    private static async Task PruneEmptyAssetFoldersAndMetasAsync(
        GitRepoClient git,
        string targetDir,
        IReadOnlySet<string> removedPaths,
        CancellationToken cancellationToken)
    {
        var candidateDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rel in removedPaths)
        {
            foreach (var dirRel in EnumerateAssetAncestorDirs(rel))
                candidateDirs.Add(dirRel);
        }

        var removedMetas = new List<string>();
        foreach (var dirRel in candidateDirs.OrderByDescending(static d => d.Length))
        {
            var fullDir = Path.Combine(targetDir, dirRel.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(fullDir) && !Directory.EnumerateFileSystemEntries(fullDir).Any())
            {
                Directory.Delete(fullDir);
                var metaFull = $"{fullDir}.meta";
                if (File.Exists(metaFull))
                {
                    File.Delete(metaFull);
                    removedMetas.Add($"{dirRel}.meta");
                }
            }
        }

        if (removedMetas.Count > 0)
            await ForceRemoveFromIndexAsync(git, removedMetas, cancellationToken);
    }

    private static IEnumerable<string> EnumerateAssetAncestorDirs(string relPath)
    {
        if (!relPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
            relPath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var slash = relPath.LastIndexOf('/');
        while (slash > "Assets".Length)
        {
            var dirRel = relPath[..slash];
            yield return dirRel;
            slash = dirRel.LastIndexOf('/');
        }
    }

    private static Task ForceRemoveFromIndexAsync(GitRepoClient git, IEnumerable<string> paths, CancellationToken cancellationToken) =>
        git.RunAsync(
            ["update-index", "--force-remove", "-z", "--stdin"],
            standardInput: string.Join('\0', paths) + "\0",
            cancellationToken: cancellationToken);

    private static async Task<string?> TryDescribeUpstreamTagAsync(
        GitRepoClient git,
        string commit,
        CancellationToken cancellationToken)
    {
        var res = await git.ExecuteAsync(
            ["tag", "--points-at", commit, "sfm/upstream-v*"],
            validation: CommandResultValidation.None,
            cancellationToken: cancellationToken);
        if (res.ExitCode != 0)
            return null;

        return res.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderBy(static t => t, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static async Task<bool> ShouldProtectRecoveredShaderAsync(
        GitRepoClient git,
        string mainBlobOid,
        string nextBlobOid,
        CancellationToken cancellationToken)
    {
        var nextBytes = await git.RunBinaryAsync(["cat-file", "blob", nextBlobOid], cancellationToken: cancellationToken);
        var mainBytes = await git.RunBinaryAsync(["cat-file", "blob", mainBlobOid], cancellationToken: cancellationToken);
        if (LooksBinary(nextBytes) || LooksBinary(mainBytes))
            return false;

        return UnityAssetIndexer.IsDummyShaderSource(Encoding.UTF8.GetString(nextBytes)) &&
               !UnityAssetIndexer.IsDummyShaderSource(Encoding.UTF8.GetString(mainBytes));
    }

    private static bool LooksBinary(ReadOnlySpan<byte> bytes) =>
        LfsArchiveService.IsLfsPointer(bytes) || bytes[..Math.Min(bytes.Length, 8192)].IndexOf((byte)0) >= 0;

    private static async Task<Dictionary<string, TreeBlob>> LsTreeAsync(
        GitRepoClient git,
        string commit,
        StringComparer pathComparer,
        CancellationToken cancellationToken)
    {
        var output = await git.RunAsync(["ls-tree", "-r", "-z", commit], cancellationToken: cancellationToken);
        var map = new Dictionary<string, TreeBlob>(pathComparer);
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab <= 0) continue;

            var header = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (header.Length >= 3 && string.Equals(header[1], "blob", StringComparison.Ordinal))
                map[entry[(tab + 1)..]] = new TreeBlob(header[0], header[2]);
        }

        return map;
    }

    private static async Task<GuidIndex> BuildGuidIndexAsync(
        GitRepoClient git,
        string commit,
        StringComparer pathComparer,
        CancellationToken cancellationToken)
    {
        var index = new GuidIndex(pathComparer);
        var res = await git.ExecuteAsync(
            ["grep", "-I", "-E", "^(guid:|folderAsset:)", commit, "--", ":(glob)Assets/**/*.meta", ":(glob)Assets/*.meta"],
            validation: CommandResultValidation.None,
            cancellationToken: cancellationToken);

        if (res.ExitCode is not (0 or 1))
            throw new InvalidOperationException($"git grep failed on {commit}: {res.StandardError.Trim()}");

        var prefixLen = commit.Length + 1;
        var rawGuids = new Dictionary<string, string>(pathComparer);
        var folders = new HashSet<string>(pathComparer);

        foreach (var line in res.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length <= prefixLen) continue;
            var rest = line[prefixLen..];

            var metaGuidSep = rest.IndexOf(".meta:guid:", StringComparison.Ordinal);
            if (metaGuidSep > 0)
            {
                var guid = rest[(metaGuidSep + ".meta:guid:".Length)..].Trim().ToLowerInvariant();
                if (UnityMetaFileHelper.IsValidGuid(guid))
                    rawGuids[rest[..metaGuidSep]] = guid;
                continue;
            }

            var metaFolderSep = rest.IndexOf(".meta:folderAsset:", StringComparison.Ordinal);
            if (metaFolderSep > 0)
            {
                var val = rest[(metaFolderSep + ".meta:folderAsset:".Length)..].Trim();
                if (val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("true", StringComparison.OrdinalIgnoreCase))
                    folders.Add(rest[..metaFolderSep]);
            }
        }

        foreach (var (assetPath, guid) in rawGuids.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var metaPath = $"{assetPath}.meta";
            if (folders.Contains(assetPath))
            {
                index.OwnedTreePaths.Add(metaPath);
                index.FolderGuidByPath[assetPath] = guid;
            }
            else if (index.AssetPathByFileGuid.TryAdd(guid, assetPath))
            {
                index.OwnedTreePaths.Add(metaPath);
                index.OwnedTreePaths.Add(assetPath);
            }
        }

        return index;
    }

    private static string ShortSha(string sha, int len = 8) =>
        sha.Length <= len ? sha : sha[..len];

    internal readonly record struct TreeBlob(string Mode, string Oid);

    private readonly record struct ConflictIndexStages(TreeBlob? Base, TreeBlob? Ours, TreeBlob? Theirs);

    internal readonly record struct AssetUnit(string AssetPath, TreeBlob? AssetBlob, string MetaPath, TreeBlob MetaBlob);

    private sealed class ProjectionState(StringComparer pathComparer)
    {
        public StringComparer PathComparer { get; } = pathComparer;
        public HashSet<string> PathsToRemove { get; } = new(pathComparer);
        public Dictionary<string, TreeBlob> FastForwardBlobs { get; } = new(pathComparer);
        public Dictionary<string, byte[]> CleanMergedWrites { get; } = new(pathComparer);
        public Dictionary<string, byte[]> ConflictDiskWrites { get; } = new(pathComparer);
        public Dictionary<string, ConflictIndexStages> ConflictStages { get; } = new(pathComparer);
        public List<string> MergedFiles { get; } = [];
        public List<string> ProtectedShaders { get; } = [];
        public List<string> DeletedModifiedLocally { get; } = [];
        public List<string> SkippedDeletedLocally { get; } = [];
        public List<UpgradeConflict> Conflicts { get; } = [];
        public int UnchangedAssets { get; set; }
        public int FastForwardedCount { get; set; }
        public int AddedCount { get; set; }
        public int DeletedCount { get; set; }
        public int Merged3WayCount { get; set; }
    }

    internal sealed class GuidIndex(StringComparer pathComparer)
    {
        public Dictionary<string, string> AssetPathByFileGuid { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> FolderGuidByPath { get; } = new(pathComparer);
        public HashSet<string> OwnedTreePaths { get; } = new(pathComparer);

        public bool TryGetUnit(string guid, IReadOnlyDictionary<string, TreeBlob> tree, out AssetUnit unit)
        {
            if (AssetPathByFileGuid.TryGetValue(guid, out var assetPath))
            {
                var metaPath = $"{assetPath}.meta";
                var metaBlob = tree[metaPath];
                TreeBlob? assetBlob = tree.TryGetValue(assetPath, out var ab) ? ab : null;
                unit = new AssetUnit(assetPath, assetBlob, metaPath, metaBlob);
                return true;
            }

            unit = default;
            return false;
        }
    }
}
