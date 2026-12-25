using System.Diagnostics;
using System.Text;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Upgrade;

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
            targetDir, workBranch, fromRef, toRef, baseCommit, targetCommit, dryRun,
            NoUpstreamChanges: true, MergeHeadWritten: false,
            UnchangedAssets: 0, FastForwarded: 0, Added: 0, Deleted: 0, Merged3Way: 0,
            MergedFiles: [], ProtectedShaders: [], DeletedUpstreamModifiedLocally: [],
            SkippedDeletedLocally: [], Conflicts: [], DurationMs: durationMs);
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
        var resolvedToRef = await UnityUpgradeGitHelper.TryDescribeUpstreamTagAsync(git, targetCommit, cancellationToken) ?? requestedToRef;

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
            resolvedFromRef = await UnityUpgradeGitHelper.TryDescribeUpstreamTagAsync(git, baseCommit, cancellationToken)
                ?? UnityUpgradeGitHelper.ShortSha(baseCommit, 12);
        }

        if (string.Equals(baseCommit, targetCommit, StringComparison.Ordinal))
        {
            return UnityUpgradeSummary.Empty(
                targetDir, workBranch, resolvedFromRef, resolvedToRef, baseCommit, targetCommit, dryRun, sw.ElapsedMilliseconds);
        }

        var ignoreCase = string.Equals(await git.TryGetConfigAsync("core.ignorecase", cancellationToken), "true", StringComparison.OrdinalIgnoreCase);
        var pathComparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var lfsObjectsDir = await UnityUpgradeGitHelper.ResolveLfsObjectsDirAsync(git, targetDir, cancellationToken);
        var lfsCtx = new LfsResolutionContext(git, targetDir, lfsObjectsDir);

        var baseTree = await UnityUpgradeGitHelper.LsTreeAsync(git, baseCommit, pathComparer, cancellationToken);
        var nextTree = await UnityUpgradeGitHelper.LsTreeAsync(git, targetCommit, pathComparer, cancellationToken);
        var mainTree = await UnityUpgradeGitHelper.LsTreeAsync(git, workHeadCommit, pathComparer, cancellationToken);

        var baseGuids = await UnityUpgradeGitHelper.BuildGuidIndexAsync(git, baseCommit, baseTree, pathComparer, cancellationToken);
        var nextGuids = await UnityUpgradeGitHelper.BuildGuidIndexAsync(git, targetCommit, nextTree, pathComparer, cancellationToken);
        var mainGuids = await UnityUpgradeGitHelper.BuildGuidIndexAsync(git, workHeadCommit, mainTree, pathComparer, cancellationToken);

        var state = new UpgradeProjectionState(pathComparer);
        await ProjectGuidTrackedAssetsAsync(lfsCtx, state, baseTree, nextTree, mainTree, baseGuids, nextGuids, mainGuids, cancellationToken);
        await ProjectNonGuidPathsAsync(lfsCtx, state, baseTree, nextTree, mainTree, baseGuids, nextGuids, cancellationToken);

        foreach (var writtenPath in state.FastForwardBlobs.Keys
                     .Concat(state.FilteredFastForwardWrites.Keys)
                     .Concat(state.CleanMergedWrites.Keys)
                     .Concat(state.ConflictDiskWrites.Keys)
                     .Concat(state.ConflictStages.Keys))
        {
            state.PathsToRemove.Remove(writtenPath);
        }

        if (!dryRun)
        {
            await UnityUpgradeWorkingTreeApplier.ApplyAsync(lfsCtx, _fixes, state, nextTree, nextGuids, mainGuids, cancellationToken);

            var mergeMsg = $"Upgrade Unity project ({resolvedFromRef} -> {resolvedToRef})";
            await File.WriteAllTextAsync(mergeHeadPath, $"{targetCommit}\n", FileOps.Utf8NoBom, cancellationToken);
            await File.WriteAllTextAsync(mergeMsgPath, $"{mergeMsg}\n", FileOps.Utf8NoBom, cancellationToken);

            _logger.LogInformation(
                "Staged GUID-mapped upgrade ({FromRef} -> {ToRef}) on '{WorkBranch}' with MERGE_HEAD={TargetCommit} (conflicts={Conflicts}).",
                resolvedFromRef, resolvedToRef, workBranch, UnityUpgradeGitHelper.ShortSha(targetCommit), state.Conflicts.Count);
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
            Conflicts: state.Conflicts.Select(static c => new UpgradeConflict(c.Path, c.Kind, c.Message)).ToList(),
            DurationMs: sw.ElapsedMilliseconds);
    }

    private static async Task ProjectGuidTrackedAssetsAsync(
        LfsResolutionContext lfsCtx,
        UpgradeProjectionState state,
        IReadOnlyDictionary<string, TreeBlob> baseTree,
        IReadOnlyDictionary<string, TreeBlob> nextTree,
        IReadOnlyDictionary<string, TreeBlob> mainTree,
        GuidIndex baseGuids,
        GuidIndex nextGuids,
        GuidIndex mainGuids,
        CancellationToken cancellationToken)
    {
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

            if (await UnityUpgradeGitHelper.BlobsHaveSamePayloadAsync(lfsCtx, mainU.AssetBlob, baseU.AssetBlob, cancellationToken) &&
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
            var pathChanged = !state.PathComparer.Equals(baseU.AssetPath, nextU.AssetPath);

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
            if (pathChanged && state.PathComparer.Equals(mainU.AssetPath, baseU.AssetPath))
            {
                if (mainTree.ContainsKey(nextU.AssetPath) && !state.PathsToRemove.Contains(nextU.AssetPath))
                {
                    state.Conflicts.Add((
                        nextU.AssetPath,
                        "pathCollision",
                        $"Upstream moved '{baseU.AssetPath}' -> '{nextU.AssetPath}' (guid {guid}), but working branch already has another file there."));
                    continue;
                }

                destAssetPath = nextU.AssetPath;
                state.PathsToRemove.Add(mainU.AssetPath);
                state.PathsToRemove.Add(mainU.MetaPath);
            }

            var movedDest = !state.PathComparer.Equals(destAssetPath, mainU.AssetPath);
            if (nextU.AssetBlob is { } nextAssetBlob)
            {
                await ProjectBlob3WayAsync(
                    lfsCtx, state, destAssetPath, baseU.AssetBlob, nextAssetBlob, mainU.AssetBlob,
                    movedDest, trackCounts: true, isMeta: false,
                    protectShader: destAssetPath.EndsWith(".shader", StringComparison.OrdinalIgnoreCase),
                    cancellationToken);
            }

            await ProjectBlob3WayAsync(
                lfsCtx, state, $"{destAssetPath}.meta", baseU.MetaBlob, nextU.MetaBlob, mainU.MetaBlob,
                movedDest, trackCounts: false, isMeta: true, protectShader: false, cancellationToken);
        }

        // Pass 3: additions (paths vacated by unmodified deletions or moves can be occupied cleanly).
        foreach (var (guid, nextU) in addedGuids)
        {
            if (mainGuids.AssetPathByFileGuid.ContainsKey(guid))
                continue;

            if (mainTree.TryGetValue(nextU.AssetPath, out var existingMain) && !state.PathsToRemove.Contains(nextU.AssetPath))
            {
                state.ConflictStages[nextU.AssetPath] = new ConflictIndexStages(null, existingMain, nextU.AssetBlob ?? nextU.MetaBlob);
                state.Conflicts.Add((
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
    }

    private static async Task ProjectNonGuidPathsAsync(
        LfsResolutionContext lfsCtx,
        UpgradeProjectionState state,
        IReadOnlyDictionary<string, TreeBlob> baseTree,
        IReadOnlyDictionary<string, TreeBlob> nextTree,
        IReadOnlyDictionary<string, TreeBlob> mainTree,
        GuidIndex baseGuids,
        GuidIndex nextGuids,
        CancellationToken cancellationToken)
    {
        var nonGuidPaths = new HashSet<string>(state.PathComparer);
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
                    lfsCtx, state, path, baseBlob, nextBlob, mainBlob,
                    movedDest: false, trackCounts: true, isMeta: false, protectShader: false, cancellationToken);
            }
            else if (hasNext)
            {
                if (!hasMain)
                {
                    state.FastForwardBlobs[path] = nextBlob;
                    state.AddedCount++;
                }
                else if (!await UnityUpgradeGitHelper.BlobsHaveSamePayloadAsync(lfsCtx, mainBlob, nextBlob, cancellationToken))
                {
                    state.ConflictStages[path] = new ConflictIndexStages(null, mainBlob, nextBlob);
                    state.Conflicts.Add((path, "addAddConflict", $"Both working branch and upstream added '{path}' with different contents."));
                }
            }
            else if (hasMain)
            {
                if (await UnityUpgradeGitHelper.BlobsHaveSamePayloadAsync(lfsCtx, mainBlob, baseBlob, cancellationToken))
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

        var resolved = await WslInterop.ResolveHostPathAsync(raw, cancellationToken);
        return Path.IsPathRooted(resolved) ? Path.GetFullPath(resolved) : Path.GetFullPath(resolved, baseDir);
    }

    private static async Task ProjectBlob3WayAsync(
        LfsResolutionContext lfsCtx,
        UpgradeProjectionState state,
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
            await ShouldProtectRecoveredShaderAsync(lfsCtx, shaderMain.Oid, nextBlob.Oid, cancellationToken))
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

        var oursPayload = await UnityUpgradeGitHelper.TryResolveBlobPayloadAsync(lfsCtx, oursBlob.Oid, cancellationToken);
        var basePayload = await UnityUpgradeGitHelper.TryResolveBlobPayloadAsync(lfsCtx, ancBlob.Oid, cancellationToken);
        var nextPayload = await UnityUpgradeGitHelper.TryResolveBlobPayloadAsync(lfsCtx, nextBlob.Oid, cancellationToken);

        if (oursPayload.Resolved && basePayload.Resolved && nextPayload.Resolved)
        {
            if (basePayload.Bytes.AsSpan().SequenceEqual(nextPayload.Bytes) ||
                oursPayload.Bytes.AsSpan().SequenceEqual(nextPayload.Bytes))
            {
                if (movedDest)
                    state.FastForwardBlobs[destPath] = oursBlob;
                return;
            }

            if (oursPayload.Bytes.AsSpan().SequenceEqual(basePayload.Bytes))
            {
                if (oursPayload.WasLfsPointer || nextPayload.WasLfsPointer)
                    state.FilteredFastForwardWrites[destPath] = nextPayload.Bytes;
                else
                    state.FastForwardBlobs[destPath] = nextBlob;
                if (trackCounts)
                    state.FastForwardedCount++;
                return;
            }
        }

        if (!oursPayload.Resolved || !basePayload.Resolved || !nextPayload.Resolved ||
            UnityUpgradeGitHelper.LooksBinaryPayload(oursPayload.Bytes) ||
            UnityUpgradeGitHelper.LooksBinaryPayload(basePayload.Bytes) ||
            UnityUpgradeGitHelper.LooksBinaryPayload(nextPayload.Bytes))
        {
            if (movedDest)
                state.FastForwardBlobs[destPath] = oursBlob;
            state.ConflictStages[destPath] = new ConflictIndexStages(ancBlob, oursBlob, nextBlob);
            state.Conflicts.Add((
                destPath,
                "binaryConflict",
                "Binary or LFS asset modified in both working branch and upstream; kept working branch version."));
            return;
        }

        var merged = await GitMergeFile.MergeBytesAsync(
            oursPayload.Bytes, basePayload.Bytes, nextPayload.Bytes, destPath, cancellationToken);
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
            var mixedLfsText = oursPayload.WasLfsPointer != nextPayload.WasLfsPointer ||
                               basePayload.WasLfsPointer != oursPayload.WasLfsPointer;
            state.ConflictStages[destPath] = new ConflictIndexStages(
                ancBlob,
                oursBlob,
                nextBlob,
                BaseSmudged: mixedLfsText && basePayload.WasLfsPointer ? basePayload.Bytes : null,
                OursSmudged: mixedLfsText && oursPayload.WasLfsPointer ? oursPayload.Bytes : null,
                TheirsSmudged: mixedLfsText && nextPayload.WasLfsPointer ? nextPayload.Bytes : null);
            state.Conflicts.Add((
                destPath,
                isMeta ? "metaConflict" : "contentConflict",
                isMeta ? "3-way merge conflict in .meta file." : "3-way text merge conflict."));
        }
    }

    private static async Task<bool> ShouldProtectRecoveredShaderAsync(
        LfsResolutionContext lfsCtx,
        string mainBlobOid,
        string nextBlobOid,
        CancellationToken cancellationToken)
    {
        var nextPayload = await UnityUpgradeGitHelper.TryResolveBlobPayloadAsync(lfsCtx, nextBlobOid, cancellationToken);
        var mainPayload = await UnityUpgradeGitHelper.TryResolveBlobPayloadAsync(lfsCtx, mainBlobOid, cancellationToken);
        if (!nextPayload.Resolved || !mainPayload.Resolved ||
            UnityUpgradeGitHelper.LooksBinaryPayload(nextPayload.Bytes) ||
            UnityUpgradeGitHelper.LooksBinaryPayload(mainPayload.Bytes))
        {
            return false;
        }

        return UnityAssetIndexer.IsDummyShaderSource(Encoding.UTF8.GetString(nextPayload.Bytes)) &&
               !UnityAssetIndexer.IsDummyShaderSource(Encoding.UTF8.GetString(mainPayload.Bytes));
    }
}
