using AssetRipper.Assets;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal readonly record struct CollectionGuidStats(
    int TotalAssets,
    int UniqueAssets,
    int CollidingAssets,
    int CollisionGroups,
    int BaselineMatches,
    int AddressablesMatches);

/// <summary>
/// Reconciles deterministic Unity GUIDs across exported <see cref="IExportCollection"/> instances
/// using Addressables catalog <c>OriginalPath</c> claims, live <see cref="GuidBaseline"/> slots,
/// and content fingerprints, while stabilizing <c>_0</c>/<c>_1</c> disk-collision export order.
/// </summary>
internal static class CollectionGuidAssigner
{
    public static CollectionGuidStats Assign(
        List<IExportCollection> collections,
        GuidBaseline? baseline,
        AddressablesGuidMap? addressables,
        HashSet<UnityGuid> claimedGuids)
    {
        var entries = new List<CollectionEntry>();
        for (var i = 0; i < collections.Count; i++)
        {
            if (collections[i] is not ExportCollection ec)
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
            var primaryKey = BuildPrimaryKey(asset);
            var diskGroupKey = BuildDiskGroupKey(asset, ec.PrimaryExportExtension ?? "asset");
            entries.Add(new CollectionEntry(i, ec, asset, primaryKey, diskGroupKey));
        }

        var byPrimaryKey = new Dictionary<string, List<CollectionEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!byPrimaryKey.TryGetValue(entry.PrimaryKey, out var group))
            {
                group = [];
                byPrimaryKey[entry.PrimaryKey] = group;
            }

            group.Add(entry);
        }

        var uniqueGroups = new List<CollectionEntry>();
        var collidingGroups = new List<List<CollectionEntry>>();
        foreach (var group in byPrimaryKey.Values)
        {
            if (group.Count == 1)
                uniqueGroups.Add(group[0]);
            else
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
                if (addressables.TryClaimByOriginalPath(entry.Collection, claimedCatalogGuids, out var aaGuid))
                {
                    entry.StatelessGuid = aaGuid;
                    entry.FromAddressables = true;
                }
            }
        }

        foreach (var entry in uniqueGroups)
        {
            if (entry.StatelessGuid.IsZero)
                entry.StatelessGuid = UnityGuid.Md5Hash($"sfm:asset:v1|{entry.PrimaryKey}");
        }

        foreach (var group in collidingGroups)
        {
            collidingCount += group.Count;

            foreach (var entry in group)
                entry.Fingerprint = AssetIdentityFingerprint.Compute(entry.Collection);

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
                if (baseline.ContainsGuid(entry.StatelessGuid) && baseline.TryClaim(entry.StatelessGuid))
                {
                    entry.AssignedGuid = entry.StatelessGuid;
                    entry.MatchedBaselineSlot = baseline.TryFindSlotIndex(entry.DiskGroupKey, entry.StatelessGuid);
                    entry.Collection.SetGuid(entry.StatelessGuid);
                    entry.IsAssigned = true;
                    baselineMatchedCount++;
                }
            }
        }

        // Pass 2: Remaining unique assets claim exact-path baseline GUIDs (e.g. pre-SFM random GUIDs) or use StatelessGuid.
        foreach (var entry in uniqueGroups)
        {
            if (entry.IsAssigned)
                continue;

            UnityGuid guid;
            if (baseline is not null && baseline.TryClaimExactPath(entry.DiskGroupKey, out var baselineGuid))
            {
                guid = baselineGuid;
                entry.MatchedBaselineSlot = -1;
                baselineMatchedCount++;
            }
            else
            {
                guid = AllocateUnique(entry.StatelessGuid, entry.PrimaryKey, claimedGuids);
                if (entry.FromAddressables && guid == entry.StatelessGuid)
                    addressablesMatchedCount++;
            }

            entry.AssignedGuid = guid;
            entry.Collection.SetGuid(guid);
            entry.IsAssigned = true;
        }

        // Pass 3: Remaining colliding assets claim unclaimed baseline slots for their DiskGroupKey or use StatelessGuid.
        foreach (var group in collidingGroups)
        {
            if (baseline is not null)
            {
                var remainingByDiskKey = new Dictionary<string, Queue<GuidBaseline.BaselineSlot>>(StringComparer.Ordinal);
                foreach (var entry in group)
                {
                    if (entry.IsAssigned || remainingByDiskKey.ContainsKey(entry.DiskGroupKey))
                        continue;

                    var q = new Queue<GuidBaseline.BaselineSlot>();
                    foreach (var slot in baseline.GetUnclaimedSlots(entry.DiskGroupKey))
                    {
                        if (baseline.TryClaim(slot.Guid))
                            q.Enqueue(slot);
                    }

                    remainingByDiskKey[entry.DiskGroupKey] = q;
                }

                foreach (var entry in group)
                {
                    if (entry.IsAssigned)
                        continue;

                    var remainingSlots = remainingByDiskKey[entry.DiskGroupKey];
                    if (remainingSlots.Count == 0)
                        continue;

                    var slot = remainingSlots.Dequeue();
                    entry.AssignedGuid = slot.Guid;
                    entry.MatchedBaselineSlot = slot.SlotIndex;
                    entry.Collection.SetGuid(slot.Guid);
                    entry.IsAssigned = true;
                    baselineMatchedCount++;
                }
            }

            foreach (var entry in group)
            {
                if (entry.IsAssigned)
                    continue;

                var guid = AllocateUnique(entry.StatelessGuid, entry.PrimaryKey, claimedGuids);
                if (entry.FromAddressables && guid == entry.StatelessGuid)
                    addressablesMatchedCount++;

                entry.AssignedGuid = guid;
                entry.Collection.SetGuid(guid);
                entry.IsAssigned = true;
            }
        }

        // Stabilize export order within disk-path collision groups so _0/_1 suffixes stay stable.
        StabilizeDiskCollisionOrder(collections, entries);

        return new CollectionGuidStats(
            TotalAssets: entries.Count,
            UniqueAssets: uniqueGroups.Count,
            CollidingAssets: collidingCount,
            CollisionGroups: collidingGroups.Count,
            BaselineMatches: baselineMatchedCount,
            AddressablesMatches: addressablesMatchedCount);
    }

    internal static UnityGuid AllocateUnique(UnityGuid candidate, string seed, HashSet<UnityGuid> claimedGuids)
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

    internal static string BuildPrimaryKey(IUnityObjectBase asset)
    {
        var dir = NormalizePath(FileSystem.FixInvalidPathCharacters(asset.GetBestDirectory()));
        var name = NormalizeSanitizedFileName(asset).ToLowerInvariant();
        return $"{asset.ClassID}|{dir}|{name}";
    }

    internal static string NormalizeSanitizedFileName(IUnityObjectBase asset)
    {
        var name = asset.GetBestName();
        name = FileSystem.RemoveCloneSuffixes(name);
        name = FileSystem.RemoveInstanceSuffixes(name);
        name = name.Trim();
        return string.IsNullOrEmpty(name)
            ? asset.ClassName
            : FileSystem.FixInvalidFileNameCharacters(name);
    }

    internal static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().Trim('/').ToLowerInvariant();

    private static string BuildDiskGroupKey(IUnityObjectBase asset, string exportExtension)
    {
        var dir = NormalizePath(FileSystem.FixInvalidPathCharacters(asset.GetBestDirectory()));
        var stem = NormalizeSanitizedFileName(asset).ToLowerInvariant();
        var ext = exportExtension.TrimStart('.').ToLowerInvariant();
        return $"{dir}/{stem}.{ext}";
    }

    private static void StabilizeDiskCollisionOrder(List<IExportCollection> collections, List<CollectionEntry> entries)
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

        foreach (var group in byDiskGroup.Values)
        {
            if (group.Count <= 1)
                continue;

            var indices = new int[group.Count];
            for (var i = 0; i < group.Count; i++)
                indices[i] = group[i].ListIndex;
            Array.Sort(indices);

            group.Sort(static (a, b) =>
            {
                var aHasSlot = a.MatchedBaselineSlot.HasValue;
                var bHasSlot = b.MatchedBaselineSlot.HasValue;
                if (aHasSlot != bHasSlot)
                    return aHasSlot ? -1 : 1;
                if (aHasSlot && bHasSlot)
                {
                    var slotCmp = a.MatchedBaselineSlot!.Value.CompareTo(b.MatchedBaselineSlot!.Value);
                    if (slotCmp != 0)
                        return slotCmp;
                }

                var fpCmp = string.CompareOrdinal(a.Fingerprint, b.Fingerprint);
                if (fpCmp != 0)
                    return fpCmp;

                return string.CompareOrdinal(a.AssignedGuid.ToString(), b.AssignedGuid.ToString());
            });

            for (var i = 0; i < group.Count; i++)
                collections[indices[i]] = group[i].Collection;
        }
    }

    private static int CompareCollidingEntries(CollectionEntry a, CollectionEntry b)
    {
        var cmp = string.CompareOrdinal(a.Fingerprint, b.Fingerprint);
        if (cmp != 0)
            return cmp;

        cmp = string.CompareOrdinal(a.Asset.AssetBundleName ?? string.Empty, b.Asset.AssetBundleName ?? string.Empty);
        if (cmp != 0)
            return cmp;

        cmp = string.CompareOrdinal(a.Asset.Collection.Name, b.Asset.Collection.Name);
        if (cmp != 0)
            return cmp;

        return a.Asset.PathID.CompareTo(b.Asset.PathID);
    }

    private sealed class CollectionEntry(
        int listIndex,
        ExportCollection collection,
        IUnityObjectBase asset,
        string primaryKey,
        string diskGroupKey)
    {
        public int ListIndex { get; } = listIndex;
        public ExportCollection Collection { get; } = collection;
        public IUnityObjectBase Asset { get; } = asset;
        public string PrimaryKey { get; } = primaryKey;
        public string DiskGroupKey { get; } = diskGroupKey;
        public string Fingerprint { get; set; } = string.Empty;
        public UnityGuid StatelessGuid { get; set; }
        public bool FromAddressables { get; set; }
        public bool IsAssigned { get; set; }
        public UnityGuid AssignedGuid { get; set; }
        public int? MatchedBaselineSlot { get; set; }
    }
}
