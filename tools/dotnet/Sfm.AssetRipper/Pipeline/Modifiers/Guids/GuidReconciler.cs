using AssetRipper.Assets;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Primitives;
using Sfm.Common.Services;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal readonly record struct ReconcileOptions(
    GuidBaseline? Baseline,
    AddressablesGuidMap? Addressables,
    HashSet<UnityGuid> ClaimedGuids,
    bool TrackResourcesSlots);

internal readonly record struct ReconcileStats(
    int UniqueAssets,
    int CollidingAssets,
    int CollisionGroups,
    int BaselineMatches,
    int AddressablesMatches);

internal sealed class GuidReconcileEntry(
    IUnityObjectBase asset,
    IEnumerable<IUnityObjectBase> collectionAssets,
    string normalizedDir,
    string primaryKey,
    string baselineDiskKey,
    bool needsAssignment = true,
    bool skipBaselineReservation = false,
    ExportCollection? unityCollection = null)
{
    public IUnityObjectBase Asset { get; } = asset;
    public IEnumerable<IUnityObjectBase> CollectionAssets { get; } = collectionAssets;
    public string NormalizedDir { get; } = normalizedDir;
    public string PrimaryKey { get; } = primaryKey;
    public string BaselineDiskKey { get; } = baselineDiskKey;
    public bool NeedsAssignment { get; } = needsAssignment;
    public bool SkipBaselineReservation { get; } = skipBaselineReservation;
    public ExportCollection? UnityCollection { get; } = unityCollection;
    public string Fingerprint { get; set; } = string.Empty;
    public UnityGuid StatelessGuid { get; set; }
    public bool FromAddressables { get; set; }
    public bool IsAssigned { get; set; }
    public UnityGuid AssignedGuid { get; set; }
    public int? MatchedResourcesSlot { get; set; }
}

/// <summary>
/// Shared 4-pass deterministic GUID reconciliation engine used by both UnityProject
/// (<see cref="CollectionGuidAssigner"/>) and standalone PrimaryContent
/// (<see cref="PrimaryContentCollisionAssigner"/>):
/// Pass 0 computes Addressables/stateless GUIDs, Pass 1 reserves exact baseline StatelessGuid matches,
/// Pass 2 claims unique exact-path/logical-group baseline GUIDs or allocates stateless GUIDs, and
/// Pass 3 claims colliding logical-group/Resources baseline GUIDs or allocates stateless GUIDs.
/// </summary>
internal static class GuidReconciler
{
    public static ReconcileStats ReconcileEntries(
        IReadOnlyList<GuidReconcileEntry> entries,
        ReconcileOptions options)
    {
        var baseline = options.Baseline;
        var addressables = options.Addressables;
        var claimedGuids = options.ClaimedGuids;

        var byPrimaryKey = new Dictionary<string, List<GuidReconcileEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!byPrimaryKey.TryGetValue(entry.PrimaryKey, out var group))
            {
                group = [];
                byPrimaryKey[entry.PrimaryKey] = group;
            }

            group.Add(entry);
        }

        var uniqueEntries = new List<GuidReconcileEntry>();
        var collidingGroups = new List<List<GuidReconcileEntry>>();
        foreach (var group in byPrimaryKey.Values)
        {
            if (group.Count == 1)
                uniqueEntries.Add(group[0]);
            else if (group.Any(static e => e.NeedsAssignment))
                collidingGroups.Add(group);
        }

        collidingGroups.Sort(static (a, b) => string.CompareOrdinal(a[0].PrimaryKey, b[0].PrimaryKey));

        var collidingCount = 0;
        var baselineMatchedCount = 0;
        var addressablesMatchedCount = 0;

        // Pass 0: Compute intrinsic StatelessGuid for every entry (Addressables catalog GUID or deterministic hash).
        if (addressables is not null)
        {
            var claimedCatalogGuids = new HashSet<UnityGuid>(claimedGuids);
            foreach (var entry in entries)
            {
                if (entry.IsAssigned)
                    continue;

                var matched = entry.UnityCollection is not null
                    ? addressables.TryClaimByOriginalPath(entry.UnityCollection, claimedCatalogGuids, out var aaGuid)
                    : addressables.TryClaimByOriginalPath(entry.Asset, claimedCatalogGuids, out aaGuid);
                if (matched)
                {
                    entry.StatelessGuid = aaGuid;
                    entry.FromAddressables = true;
                }
            }
        }

        foreach (var entry in uniqueEntries)
        {
            if (!entry.IsAssigned && entry.StatelessGuid.IsZero)
                entry.StatelessGuid = UnityGuid.Md5Hash($"sfm:asset:v1|{entry.PrimaryKey}");
        }

        foreach (var group in collidingGroups)
        {
            collidingCount += group.Count;

            foreach (var entry in group)
                entry.Fingerprint = AssetIdentityFingerprint.Compute(entry.CollectionAssets);

            group.Sort(CompareCollidingEntries);

            var fingerprintCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var entry in group)
            {
                fingerprintCounts.TryGetValue(entry.Fingerprint, out var count);
                fingerprintCounts[entry.Fingerprint] = count + 1;
            }

            var seenFingerprints = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var entry in group)
            {
                seenFingerprints.TryGetValue(entry.Fingerprint, out var dupIdx);
                seenFingerprints[entry.Fingerprint] = dupIdx + 1;

                if (entry.StatelessGuid.IsZero)
                {
                    var statelessKey = fingerprintCounts[entry.Fingerprint] == 1
                        ? $"sfm:asset:v1|{entry.PrimaryKey}|{entry.Fingerprint}"
                        : $"sfm:asset:v1|{entry.PrimaryKey}|{entry.Fingerprint}#{dupIdx}";
                    entry.StatelessGuid = UnityGuid.Md5Hash(statelessKey);
                }
            }
        }

        // Pass 1: Reserve exact StatelessGuid matches across the entire baseline first (even if reorganized
        // to another folder in Unity) so path-based fallbacks in Pass 2/3 cannot steal another asset's GUID.
        if (baseline is not null)
        {
            foreach (var entry in entries)
            {
                if (entry.IsAssigned || entry.SkipBaselineReservation)
                    continue;

                if (!entry.NeedsAssignment && byPrimaryKey[entry.PrimaryKey].Count != 1)
                    continue;

                if (baseline.ContainsGuid(entry.StatelessGuid) && baseline.TryClaim(entry.StatelessGuid))
                {
                    claimedGuids.Add(entry.StatelessGuid);
                    entry.IsAssigned = true;
                    if (entry.NeedsAssignment)
                    {
                        entry.AssignedGuid = entry.StatelessGuid;
                        if (options.TrackResourcesSlots && UnityResourcePathRules.IsUnderResources(entry.NormalizedDir))
                        {
                            entry.MatchedResourcesSlot = baseline.TryFindResourcesSlotIndex(
                                entry.BaselineDiskKey,
                                entry.StatelessGuid);
                        }

                        baselineMatchedCount++;
                    }
                }
            }
        }

        // Pass 2: Remaining unique assets claim exact-path baseline GUIDs first, then logical-group baseline GUIDs, or use StatelessGuid.
        if (baseline is not null)
        {
            foreach (var entry in uniqueEntries)
            {
                if (entry.IsAssigned || entry.SkipBaselineReservation)
                    continue;

                if (baseline.TryClaimExactPath(entry.BaselineDiskKey, out var baselineGuid))
                {
                    claimedGuids.Add(baselineGuid);
                    entry.IsAssigned = true;
                    if (entry.NeedsAssignment)
                    {
                        if (options.TrackResourcesSlots && UnityResourcePathRules.IsUnderResources(entry.NormalizedDir))
                        {
                            entry.MatchedResourcesSlot = baseline.TryFindResourcesSlotIndex(
                                entry.BaselineDiskKey,
                                baselineGuid) ?? -1;
                        }

                        entry.AssignedGuid = baselineGuid;
                        baselineMatchedCount++;
                    }
                }
            }
        }

        foreach (var entry in uniqueEntries)
        {
            if (entry.IsAssigned || !entry.NeedsAssignment)
                continue;

            UnityGuid guid;
            if (baseline is not null && baseline.TryClaimLogicalGroup(entry.BaselineDiskKey, out var baselineGuid))
            {
                guid = baselineGuid;
                claimedGuids.Add(guid);
                if (options.TrackResourcesSlots && UnityResourcePathRules.IsUnderResources(entry.NormalizedDir))
                {
                    entry.MatchedResourcesSlot = baseline.TryFindResourcesSlotIndex(
                        entry.BaselineDiskKey,
                        baselineGuid) ?? -1;
                }

                baselineMatchedCount++;
            }
            else
            {
                guid = AllocateUnique(entry.StatelessGuid, entry.PrimaryKey, claimedGuids);
                if (entry.FromAddressables && guid == entry.StatelessGuid)
                    addressablesMatchedCount++;
            }

            entry.AssignedGuid = guid;
            entry.IsAssigned = true;
        }

        // Pass 3: Remaining colliding assets claim unclaimed baseline GUIDs for their logical DiskGroupKey or use StatelessGuid.
        foreach (var group in collidingGroups)
        {
            if (baseline is not null)
            {
                var remainingResourcesByDiskKey = options.TrackResourcesSlots
                    ? new Dictionary<string, Queue<GuidBaseline.BaselineSlot>>(StringComparer.Ordinal)
                    : null;
                var remainingLogicalByDiskKey = new Dictionary<string, Queue<UnityGuid>>(StringComparer.Ordinal);

                foreach (var entry in group)
                {
                    if (entry.IsAssigned || !entry.NeedsAssignment)
                        continue;

                    if (remainingResourcesByDiskKey is not null &&
                        UnityResourcePathRules.IsUnderResources(entry.NormalizedDir))
                    {
                        if (!remainingResourcesByDiskKey.TryGetValue(entry.BaselineDiskKey, out var slotQueue))
                        {
                            slotQueue = new Queue<GuidBaseline.BaselineSlot>();
                            foreach (var slot in baseline.GetUnclaimedResourcesSlots(entry.BaselineDiskKey))
                            {
                                if (baseline.TryClaim(slot.Guid))
                                    slotQueue.Enqueue(slot);
                            }

                            remainingResourcesByDiskKey[entry.BaselineDiskKey] = slotQueue;
                        }

                        if (slotQueue.Count > 0)
                        {
                            var slot = slotQueue.Dequeue();
                            claimedGuids.Add(slot.Guid);
                            entry.AssignedGuid = slot.Guid;
                            entry.MatchedResourcesSlot = slot.SlotIndex;
                            entry.IsAssigned = true;
                            baselineMatchedCount++;
                        }
                    }
                    else
                    {
                        if (!remainingLogicalByDiskKey.TryGetValue(entry.BaselineDiskKey, out var guidQueue))
                        {
                            guidQueue = new Queue<UnityGuid>();
                            foreach (var candidate in baseline.GetUnclaimedLogicalGuids(entry.BaselineDiskKey))
                            {
                                if (baseline.TryClaim(candidate))
                                    guidQueue.Enqueue(candidate);
                            }

                            remainingLogicalByDiskKey[entry.BaselineDiskKey] = guidQueue;
                        }

                        if (guidQueue.Count > 0)
                        {
                            var guid = guidQueue.Dequeue();
                            claimedGuids.Add(guid);
                            entry.AssignedGuid = guid;
                            entry.IsAssigned = true;
                            baselineMatchedCount++;
                        }
                    }
                }
            }

            foreach (var entry in group)
            {
                if (entry.IsAssigned || !entry.NeedsAssignment)
                    continue;

                var guid = AllocateUnique(entry.StatelessGuid, entry.PrimaryKey, claimedGuids);
                if (entry.FromAddressables && guid == entry.StatelessGuid)
                    addressablesMatchedCount++;

                entry.AssignedGuid = guid;
                entry.IsAssigned = true;
            }
        }

        return new ReconcileStats(
            UniqueAssets: uniqueEntries.Count,
            CollidingAssets: collidingCount,
            CollisionGroups: collidingGroups.Count,
            BaselineMatches: baselineMatchedCount,
            AddressablesMatches: addressablesMatchedCount);
    }

    public static UnityGuid AllocateUnique(UnityGuid candidate, string seed, HashSet<UnityGuid> claimedGuids)
    {
        if (!candidate.IsZero && claimedGuids.Add(candidate))
            return candidate;

        for (var attempt = 1; ; attempt++)
        {
            var next = UnityGuid.Md5Hash($"sfm:collision:v1|{seed}|{candidate}|{attempt}");
            if (!next.IsZero && claimedGuids.Add(next))
                return next;
        }
    }

    private static int CompareCollidingEntries(GuidReconcileEntry a, GuidReconcileEntry b)
    {
        var cmp = string.CompareOrdinal(a.Fingerprint, b.Fingerprint);
        return cmp != 0 ? cmp : AssetPathNaming.CompareAssetTieBreak(a.Asset, b.Asset);
    }
}
