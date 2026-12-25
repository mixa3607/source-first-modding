using AssetRipper.Assets;
using AssetRipper.Export.PrimaryContent;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using Sfm.Common.Services;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal readonly record struct PrimaryContentCollisionStats(
    int DeduplicatedSkipped,
    int InheritedSubdirectories,
    int ResolvedSubdirectories);

/// <summary>
/// Aligns <see cref="PrimaryContentExporter"/> output paths with Unity project deduplication
/// and <c>&lt;guidPrefix&gt;/</c> collision subdirectories, reusing
/// <see cref="GuidReconciler.ReconcileEntries"/> when standalone primary-content exports
/// need deterministic GUID reconciliation.
/// </summary>
internal static class PrimaryContentCollisionAssigner
{
    public static PrimaryContentCollisionStats Assign(
        List<ExportCollectionBase> collections,
        RipperPipelineContext context,
        GuidBaseline? baseline,
        AddressablesGuidMap? addressables,
        HashSet<UnityGuid> claimedGuids)
    {
        var deduplicatedSkipped = 0;
        if (context.DeduplicatedAssets.Count > 0)
        {
            for (var i = collections.Count - 1; i >= 0; i--)
            {
                if (collections[i].PrimaryAsset is { } primary && context.DeduplicatedAssets.Contains(primary))
                {
                    collections.RemoveAt(i);
                    deduplicatedSkipped++;
                }
            }
        }

        var inheritedSubdirs = 0;
        var entries = new List<PrimaryContentEntry>(collections.Count);
        foreach (var collection in collections)
        {
            if (!collection.Exportable || collection.PrimaryAsset is not { } asset)
                continue;

            var normalizedDir = AssetPathNaming.NormalizeBestDirectory(asset);
            var isResources = UnityResourcePathRules.IsUnderResources(normalizedDir);

            if (!isResources && context.CollisionSubdirectories.TryGetValue(asset, out var inherited))
            {
                collection.CollisionSubdirectory = inherited;
                inheritedSubdirs++;
            }

            var primaryKey = AssetPathNaming.BuildPrimaryKey(asset, normalizedDir);
            var effectiveDir = string.IsNullOrEmpty(collection.CollisionSubdirectory)
                ? normalizedDir
                : $"{normalizedDir}/{collection.CollisionSubdirectory}";
            var diskKey = AssetPathNaming.BuildDiskGroupKey(
                asset,
                effectiveDir,
                collection.PrimaryExportExtension,
                FileSystem.MaxFileNameLength);
            var baselineDiskKey = AssetPathNaming.BuildDiskGroupKey(
                asset,
                normalizedDir,
                collection.PrimaryExportExtension,
                AssetPathNaming.UnityMaxFileNameLength);
            entries.Add(new PrimaryContentEntry(collection, asset, normalizedDir, primaryKey, diskKey, baselineDiskKey));
        }

        var byDiskKey = new Dictionary<string, List<PrimaryContentEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!byDiskKey.TryGetValue(entry.DiskGroupKey, out var diskGroup))
            {
                diskGroup = [];
                byDiskKey[entry.DiskGroupKey] = diskGroup;
            }

            diskGroup.Add(entry);
        }

        var collidingDiskGroups = new List<List<PrimaryContentEntry>>();
        foreach (var group in byDiskKey.Values)
        {
            if (group.Count < 2)
                continue;

            if (UnityResourcePathRules.IsUnderResources(group[0].NormalizedDir))
                continue;

            collidingDiskGroups.Add(group);
        }

        collidingDiskGroups.Sort(static (a, b) => string.CompareOrdinal(a[0].DiskGroupKey, b[0].DiskGroupKey));

        var needsComputeSet = new HashSet<PrimaryContentEntry>();
        foreach (var group in collidingDiskGroups)
        {
            foreach (var entry in group)
            {
                if (context.AssetGuids.TryGetValue(entry.Asset, out var existingGuid) && !existingGuid.IsZero)
                {
                    entry.AssignedGuid = existingGuid;
                    entry.IsAssigned = true;
                }
                else
                {
                    needsComputeSet.Add(entry);
                }
            }
        }

        if (needsComputeSet.Count > 0)
        {
            var reconcileEntries = new List<GuidReconcileEntry>(entries.Count);
            foreach (var entry in entries)
            {
                var reconcile = new GuidReconcileEntry(
                    entry.Asset,
                    entry.Collection.Assets,
                    entry.NormalizedDir,
                    entry.PrimaryKey,
                    entry.BaselineDiskKey,
                    needsAssignment: needsComputeSet.Contains(entry),
                    skipBaselineReservation: context.AssetGuids.ContainsKey(entry.Asset))
                {
                    AssignedGuid = entry.AssignedGuid,
                    IsAssigned = entry.IsAssigned,
                };
                reconcileEntries.Add(reconcile);
            }

            GuidReconciler.ReconcileEntries(
                reconcileEntries,
                new ReconcileOptions(
                    Baseline: baseline,
                    Addressables: addressables,
                    ClaimedGuids: new HashSet<UnityGuid>(claimedGuids),
                    TrackResourcesSlots: false));

            for (var i = 0; i < entries.Count; i++)
            {
                if (reconcileEntries[i].NeedsAssignment)
                {
                    entries[i].AssignedGuid = reconcileEntries[i].AssignedGuid;
                    entries[i].IsAssigned = reconcileEntries[i].IsAssigned;
                }
            }
        }

        var resolvedSubdirs = AssetPathNaming.AllocateCollisionSubdirectories(
            collidingDiskGroups,
            static e => e.AssignedGuid,
            static (e, prefix) => e.Collection.CollisionSubdirectory = prefix);

        return new PrimaryContentCollisionStats(
            DeduplicatedSkipped: deduplicatedSkipped,
            InheritedSubdirectories: inheritedSubdirs,
            ResolvedSubdirectories: resolvedSubdirs);
    }

    private sealed class PrimaryContentEntry(
        ExportCollectionBase collection,
        IUnityObjectBase asset,
        string normalizedDir,
        string primaryKey,
        string diskGroupKey,
        string baselineDiskKey)
    {
        public ExportCollectionBase Collection { get; } = collection;
        public IUnityObjectBase Asset { get; } = asset;
        public string NormalizedDir { get; } = normalizedDir;
        public string PrimaryKey { get; } = primaryKey;
        public string DiskGroupKey { get; } = diskGroupKey;
        public string BaselineDiskKey { get; } = baselineDiskKey;
        public bool IsAssigned { get; set; }
        public UnityGuid AssignedGuid { get; set; }
    }
}
