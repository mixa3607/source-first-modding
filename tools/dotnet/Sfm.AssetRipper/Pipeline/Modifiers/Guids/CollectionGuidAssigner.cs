using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.Primitives;
using Sfm.Common.Services;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal readonly record struct CollectionGuidStats(
    int TotalAssets,
    int UniqueAssets,
    int CollidingAssets,
    int CollisionGroups,
    int CollisionSubdirectories,
    int BaselineMatches,
    int AddressablesMatches);

/// <summary>
/// Reconciles deterministic Unity GUIDs across exported <see cref="IExportCollection"/> instances
/// via <see cref="GuidReconciler"/> and routes colliding assets outside <c>Assets/Resources/</c>
/// into deterministic <c>&lt;parent&gt;/&lt;guidPrefix&gt;/&lt;Name&gt;.&lt;ext&gt;</c> subdirectories.
/// </summary>
internal static class CollectionGuidAssigner
{
    public static CollectionGuidStats Assign(
        List<IExportCollection> collections,
        RipperPipelineContext context,
        GuidBaseline? baseline,
        AddressablesGuidMap? addressables,
        HashSet<UnityGuid> claimedGuids)
    {
        var entries = new List<CollectionEntry>();
        var reconcileEntries = new List<GuidReconcileEntry>();

        for (var i = 0; i < collections.Count; i++)
        {
            if (!collections[i].Exportable || collections[i] is not ExportCollection ec)
                continue;

            if (ec.PrimaryAsset is null || ec is ManagerExportCollection)
            {
                try
                {
                    if (!ec.GUID.IsZero)
                        claimedGuids.Add(ec.GUID);
                }
                catch (NotSupportedException)
                {
                    // Multi-asset wrapper collections without a single GUID throw NotSupportedException.
                }

                continue;
            }

            var asset = ec.PrimaryAsset;
            var normalizedDir = AssetPathNaming.NormalizeBestDirectory(asset);
            var primaryKey = AssetPathNaming.BuildPrimaryKey(asset, normalizedDir);
            var diskGroupKey = AssetPathNaming.BuildDiskGroupKey(
                asset,
                normalizedDir,
                ec.PrimaryExportExtension ?? "asset",
                AssetPathNaming.UnityMaxFileNameLength);

            var reconcile = new GuidReconcileEntry(
                asset,
                ec.Assets,
                normalizedDir,
                primaryKey,
                diskGroupKey,
                needsAssignment: true,
                skipBaselineReservation: false,
                unityCollection: ec);
            reconcileEntries.Add(reconcile);
            entries.Add(new CollectionEntry(i, ec, diskGroupKey, reconcile));
        }

        var reconcileStats = GuidReconciler.ReconcileEntries(
            reconcileEntries,
            new ReconcileOptions(
                Baseline: baseline,
                Addressables: addressables,
                ClaimedGuids: claimedGuids,
                TrackResourcesSlots: true));

        foreach (var entry in entries)
            entry.Collection.SetGuid(entry.Reconcile.AssignedGuid);

        // Route case-insensitive disk-path collision groups outside Assets/Resources/ into <guidPrefix>/ subdirectories,
        // and keep Resources/ collision export order deterministic.
        var collisionSubdirCount = AssignDiskCollisionSubdirectories(collections, entries);

        // Publish assigned GUIDs and collision subdirectories to the pipeline context for PrimaryContent parity & SpriteID lookup.
        foreach (var entry in entries)
        {
            var guid = entry.Reconcile.AssignedGuid;
            context.AssetGuids[entry.Reconcile.Asset] = guid;
            if (entry.CollisionSubdirectory is not null)
                context.CollisionSubdirectories[entry.Reconcile.Asset] = entry.CollisionSubdirectory;

            if (entry.Collection is PrefabExportCollection prefabCollection)
            {
                context.AssetGuids[prefabCollection.Hierarchy] = guid;
                if (entry.CollisionSubdirectory is not null)
                    context.CollisionSubdirectories[prefabCollection.Hierarchy] = entry.CollisionSubdirectory;
            }
        }

        return new CollectionGuidStats(
            TotalAssets: entries.Count,
            UniqueAssets: reconcileStats.UniqueAssets,
            CollidingAssets: reconcileStats.CollidingAssets,
            CollisionGroups: reconcileStats.CollisionGroups,
            CollisionSubdirectories: collisionSubdirCount,
            BaselineMatches: reconcileStats.BaselineMatches,
            AddressablesMatches: reconcileStats.AddressablesMatches);
    }

    private static int AssignDiskCollisionSubdirectories(
        List<IExportCollection> collections,
        List<CollectionEntry> entries)
    {
        var byDiskGroup = new Dictionary<string, List<CollectionEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!byDiskGroup.TryGetValue(entry.DiskGroupKey, out var group))
            {
                group = [];
                byDiskGroup[entry.DiskGroupKey] = group;
            }

            group.Add(entry);
        }

        var nonResourcesCollisions = new List<List<CollectionEntry>>();
        foreach (var group in byDiskGroup.Values)
        {
            if (group.Count <= 1)
                continue;

            if (UnityResourcePathRules.IsUnderResources(group[0].Reconcile.NormalizedDir))
            {
                // Assets under Assets/Resources/ cannot be moved into subdirectories because that changes
                // Resources.Load() keys; stabilize export order so native collision suffixes stay deterministic.
                StabilizeResourcesOrder(collections, group);
                continue;
            }

            nonResourcesCollisions.Add(group);
        }

        return AssetPathNaming.AllocateCollisionSubdirectories(
            nonResourcesCollisions,
            static e => e.Reconcile.AssignedGuid,
            static (e, prefix) =>
            {
                e.CollisionSubdirectory = prefix;
                e.Collection.CollisionSubdirectory = prefix;
            });
    }

    private static void StabilizeResourcesOrder(List<IExportCollection> collections, List<CollectionEntry> group)
    {
        var indices = new int[group.Count];
        for (var i = 0; i < group.Count; i++)
            indices[i] = group[i].ListIndex;
        Array.Sort(indices);

        group.Sort(static (a, b) =>
        {
            var aHasSlot = a.Reconcile.MatchedResourcesSlot.HasValue;
            var bHasSlot = b.Reconcile.MatchedResourcesSlot.HasValue;
            if (aHasSlot != bHasSlot)
                return aHasSlot ? -1 : 1;
            if (aHasSlot && bHasSlot)
            {
                var slotCmp = a.Reconcile.MatchedResourcesSlot!.Value.CompareTo(b.Reconcile.MatchedResourcesSlot!.Value);
                if (slotCmp != 0)
                    return slotCmp;
            }

            var fpCmp = string.CompareOrdinal(a.Reconcile.Fingerprint, b.Reconcile.Fingerprint);
            if (fpCmp != 0)
                return fpCmp;

            return string.CompareOrdinal(a.Reconcile.AssignedGuid.ToString(), b.Reconcile.AssignedGuid.ToString());
        });

        for (var i = 0; i < group.Count; i++)
            collections[indices[i]] = group[i].Collection;
    }

    private sealed class CollectionEntry(
        int listIndex,
        ExportCollection collection,
        string diskGroupKey,
        GuidReconcileEntry reconcile)
    {
        public int ListIndex { get; } = listIndex;
        public ExportCollection Collection { get; } = collection;
        public string DiskGroupKey { get; } = diskGroupKey;
        public GuidReconcileEntry Reconcile { get; } = reconcile;
        public string? CollisionSubdirectory { get; set; }
    }
}
