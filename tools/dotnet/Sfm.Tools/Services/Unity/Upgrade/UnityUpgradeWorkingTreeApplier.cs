using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Bootstrap;

namespace Sfm.Tools.Services.Unity.Upgrade;

internal sealed class UpgradeProjectionState(StringComparer pathComparer)
{
    public StringComparer PathComparer { get; } = pathComparer;
    public HashSet<string> PathsToRemove { get; } = new(pathComparer);
    public Dictionary<string, TreeBlob> FastForwardBlobs { get; } = new(pathComparer);
    public Dictionary<string, byte[]> FilteredFastForwardWrites { get; } = new(pathComparer);
    public Dictionary<string, byte[]> CleanMergedWrites { get; } = new(pathComparer);
    public Dictionary<string, byte[]> ConflictDiskWrites { get; } = new(pathComparer);
    public Dictionary<string, ConflictIndexStages> ConflictStages { get; } = new(pathComparer);
    public List<string> MergedFiles { get; } = [];
    public List<string> ProtectedShaders { get; } = [];
    public List<string> DeletedModifiedLocally { get; } = [];
    public List<string> SkippedDeletedLocally { get; } = [];
    public List<(string Path, string Kind, string Message)> Conflicts { get; } = [];
    public int UnchangedAssets { get; set; }
    public int FastForwardedCount { get; set; }
    public int AddedCount { get; set; }
    public int DeletedCount { get; set; }
    public int Merged3WayCount { get; set; }
}

internal static class UnityUpgradeWorkingTreeApplier
{
    public static async Task ApplyAsync(
        LfsResolutionContext lfsCtx,
        UnityProjectFixesService fixes,
        UpgradeProjectionState state,
        IReadOnlyDictionary<string, TreeBlob> nextTree,
        GuidIndex nextGuids,
        GuidIndex mainGuids,
        CancellationToken cancellationToken)
    {
        if (state.PathsToRemove.Count > 0)
        {
            foreach (var relPath in state.PathsToRemove)
            {
                var fullPath = Path.Combine(lfsCtx.TargetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath))
                    File.Delete(fullPath);
            }

            await UnityUpgradeGitHelper.ForceRemoveFromIndexAsync(lfsCtx.Git, state.PathsToRemove, cancellationToken);
        }

        var finalFastForwards = new Dictionary<string, TreeBlob>(state.FastForwardBlobs, state.PathComparer);
        var plainBlobsToRenormalize = new Dictionary<string, TreeBlob>(state.PathComparer);
        var materializedPlainPaths = new HashSet<string>(state.PathComparer);
        var workingTreeStageWrites = new Dictionary<string, byte[]>(state.FilteredFastForwardWrites, state.PathComparer);
        foreach (var (relPath, bytes) in state.CleanMergedWrites)
            workingTreeStageWrites[relPath] = bytes;

        // Reconcile FastForwardBlobs against working branch .gitattributes filter=lfs without buffering multi-MB payloads in memory.
        if (finalFastForwards.Count > 0)
        {
            var lfsFilteredPaths = await UnityUpgradeGitHelper.CheckLfsFilteredPathsAsync(lfsCtx.Git, finalFastForwards.Keys, state.PathComparer, cancellationToken);
            var lfsPointerOids = await UnityUpgradeGitHelper.FindLfsPointerOidsAsync(
                lfsCtx, finalFastForwards.Values.Select(static b => b.Oid), cancellationToken);

            foreach (var relPath in lfsFilteredPaths.OrderBy(static p => p, StringComparer.Ordinal))
            {
                if (!finalFastForwards.TryGetValue(relPath, out var blob) || lfsPointerOids.Contains(blob.Oid))
                    continue;

                finalFastForwards.Remove(relPath);
                plainBlobsToRenormalize[relPath] = blob;
            }

            if (lfsPointerOids.Count > 0)
            {
                foreach (var (relPath, blob) in finalFastForwards.OrderBy(static kv => kv.Key, StringComparer.Ordinal).ToList())
                {
                    if (lfsFilteredPaths.Contains(relPath) || !lfsPointerOids.Contains(blob.Oid))
                        continue;

                    var fullDest = Path.Combine(lfsCtx.TargetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                    if (await UnityUpgradeGitHelper.TryMaterializeLfsPointerToFileAsync(lfsCtx, blob.Oid, fullDest, cancellationToken))
                    {
                        finalFastForwards.Remove(relPath);
                        materializedPlainPaths.Add(relPath);
                    }
                }
            }
        }

        var usedFolderGuids = new HashSet<string>(mainGuids.FolderGuidByPath.Values, StringComparer.Ordinal);
        var touchedParentFolders = new HashSet<string>(state.PathComparer);

        foreach (var relPath in finalFastForwards.Keys
                     .Concat(plainBlobsToRenormalize.Keys)
                     .Concat(materializedPlainPaths)
                     .Concat(workingTreeStageWrites.Keys)
                     .Concat(state.ConflictDiskWrites.Keys))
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
            await UnityUpgradeGitHelper.UpdateIndexAndCheckoutAsync(lfsCtx.Git, finalFastForwards, cancellationToken);

        if (plainBlobsToRenormalize.Count > 0)
            await UnityUpgradeGitHelper.RenormalizePlainBlobsAsync(lfsCtx.Git, plainBlobsToRenormalize, cancellationToken);

        await WritePayloadsToDiskAsync(lfsCtx.TargetDir, workingTreeStageWrites, cancellationToken);
        await WritePayloadsToDiskAsync(lfsCtx.TargetDir, state.ConflictDiskWrites, cancellationToken);

        var pathsToStageZero = new HashSet<string>(workingTreeStageWrites.Keys.Concat(materializedPlainPaths), state.PathComparer);
        foreach (var folderRel in touchedParentFolders.OrderBy(static d => d.Length))
        {
            var fullFolder = Path.Combine(lfsCtx.TargetDir, folderRel.Replace('/', Path.DirectorySeparatorChar));
            if (DirectoryContainsNonMetaFile(fullFolder) && fixes.WriteFolderMetaIfMissing(lfsCtx.TargetDir, fullFolder, usedFolderGuids))
                pathsToStageZero.Add($"{folderRel}.meta");
        }

        if (pathsToStageZero.Count > 0)
            await UnityUpgradeGitHelper.StagePathsWithFiltersAsync(lfsCtx.Git, pathsToStageZero, cancellationToken);

        if (state.ConflictStages.Count > 0)
            await UnityUpgradeGitHelper.WriteConflictStagesAsync(lfsCtx, state.ConflictStages, cancellationToken);

        if (state.PathsToRemove.Count > 0)
            await PruneEmptyAssetFoldersAndMetasAsync(lfsCtx.Git, lfsCtx.TargetDir, state.PathsToRemove, cancellationToken);
    }

    private static async Task WritePayloadsToDiskAsync(
        string targetDir,
        IReadOnlyDictionary<string, byte[]> writes,
        CancellationToken cancellationToken)
    {
        foreach (var (relPath, bytes) in writes.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var fullDest = Path.Combine(targetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
            await File.WriteAllBytesAsync(fullDest, bytes, cancellationToken);
        }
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
            if (Directory.Exists(fullDir))
            {
                if (Directory.EnumerateFileSystemEntries(fullDir).Any())
                    continue;
                Directory.Delete(fullDir);
            }

            var metaFull = $"{fullDir}.meta";
            if (File.Exists(metaFull))
            {
                File.Delete(metaFull);
                removedMetas.Add($"{dirRel}.meta");
            }
        }

        if (removedMetas.Count > 0)
            await UnityUpgradeGitHelper.ForceRemoveFromIndexAsync(git, removedMetas, cancellationToken);
    }

    private static bool DirectoryContainsNonMetaFile(string dirPath) =>
        Directory.Exists(dirPath) &&
        Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)
            .Any(static file => !file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase));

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
}
