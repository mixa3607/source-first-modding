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
        AddressablesGuidMap? addressables)
    {
        var entries = new List<CollectionEntry>();
        for (var i = 0; i < collections.Count; i++)
        {
            if (collections[i] is not ExportCollection ec ||
                ec.PrimaryAsset is null ||
                ec is ManagerExportCollection)
            {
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

        // Pass 0: Claim Addressables catalog GUIDs by OriginalPath across all entries.
        if (addressables is not null)
        {
            foreach (var entry in entries)
            {
                if (addressables.TryClaimByOriginalPath(entry.Collection, out var aaGuid))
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

        // Pass 1: Unique assets whose stateless GUID already exists in baseline claim their exact slot first.
        // This prevents cross-ClassID stealing when two different asset types share the same .asset disk group.
        var uniqueAssigned = new bool[uniqueGroups.Count];
        for (var i = 0; i < uniqueGroups.Count; i++)
        {
            var entry = uniqueGroups[i];
            if (baseline is null)
                continue;

            foreach (var slot in baseline.GetUnclaimedSlots(entry.DiskGroupKey))
            {
                if (slot.Guid == entry.StatelessGuid && baseline.TryClaim(slot.Guid))
                {
                    entry.AssignedGuid = slot.Guid;
                    entry.MatchedBaselineSlot = slot.SlotIndex;
                    entry.Collection.SetGuid(slot.Guid);
                    uniqueAssigned[i] = true;
                    baselineMatchedCount++;
                    break;
                }
            }
        }

        // Pass 2: Remaining unique assets claim exact-path baseline GUIDs (e.g. migrating random GUIDs) or use stateless GUID.
        for (var i = 0; i < uniqueGroups.Count; i++)
        {
            if (uniqueAssigned[i])
                continue;

            var entry = uniqueGroups[i];
            UnityGuid guid;
            if (baseline is not null && baseline.TryClaimExactPath(entry.DiskGroupKey, out var baselineGuid))
            {
                guid = baselineGuid;
                entry.MatchedBaselineSlot = -1;
                baselineMatchedCount++;
            }
            else
            {
                guid = entry.StatelessGuid;
                if (entry.FromAddressables)
                    addressablesMatchedCount++;
            }

            entry.AssignedGuid = guid;
            entry.Collection.SetGuid(guid);
        }

        // Pass 3: Colliding groups (multiple assets sharing the same PrimaryKey).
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

            var assigned = new bool[group.Count];
            if (baseline is not null)
            {
                var slotsByDiskKey = new Dictionary<string, List<GuidBaseline.BaselineSlot>>(StringComparer.Ordinal);
                var slotLookupByDiskKey = new Dictionary<string, Dictionary<UnityGuid, GuidBaseline.BaselineSlot>>(StringComparer.Ordinal);

                foreach (var entry in group)
                {
                    if (!slotsByDiskKey.ContainsKey(entry.DiskGroupKey))
                    {
                        var slots = baseline.GetUnclaimedSlots(entry.DiskGroupKey).ToList();
                        slotsByDiskKey[entry.DiskGroupKey] = slots;
                        var lookup = new Dictionary<UnityGuid, GuidBaseline.BaselineSlot>();
                        foreach (var slot in slots)
                            lookup.TryAdd(slot.Guid, slot);
                        slotLookupByDiskKey[entry.DiskGroupKey] = lookup;
                    }
                }

                // Pass 3a: exact stateless GUID matches claim their baseline slot first.
                for (var i = 0; i < group.Count; i++)
                {
                    var candidate = group[i].StatelessGuid;
                    var slotLookup = slotLookupByDiskKey[group[i].DiskGroupKey];
                    if (slotLookup.TryGetValue(candidate, out var slot) && baseline.TryClaim(slot.Guid))
                    {
                        group[i].AssignedGuid = slot.Guid;
                        group[i].MatchedBaselineSlot = slot.SlotIndex;
                        group[i].Collection.SetGuid(slot.Guid);
                        assigned[i] = true;
                        baselineMatchedCount++;
                    }
                }

                // Pass 3b: remaining items claim any unclaimed baseline slots for their own DiskGroupKey.
                var remainingByDiskKey = new Dictionary<string, Queue<GuidBaseline.BaselineSlot>>(StringComparer.Ordinal);
                foreach (var (diskKey, slots) in slotsByDiskKey)
                {
                    var q = new Queue<GuidBaseline.BaselineSlot>();
                    foreach (var slot in slots)
                    {
                        if (baseline.TryClaim(slot.Guid))
                            q.Enqueue(slot);
                    }

                    remainingByDiskKey[diskKey] = q;
                }

                for (var i = 0; i < group.Count; i++)
                {
                    if (assigned[i])
                        continue;

                    var remainingSlots = remainingByDiskKey[group[i].DiskGroupKey];
                    if (remainingSlots.Count == 0)
                        continue;

                    var slot = remainingSlots.Dequeue();
                    group[i].AssignedGuid = slot.Guid;
                    group[i].MatchedBaselineSlot = slot.SlotIndex;
                    group[i].Collection.SetGuid(slot.Guid);
                    assigned[i] = true;
                    baselineMatchedCount++;
                }
            }

            for (var i = 0; i < group.Count; i++)
            {
                if (assigned[i])
                    continue;

                if (group[i].FromAddressables)
                    addressablesMatchedCount++;

                var guid = group[i].StatelessGuid;
                group[i].AssignedGuid = guid;
                group[i].Collection.SetGuid(guid);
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
        public UnityGuid AssignedGuid { get; set; }
        public int? MatchedBaselineSlot { get; set; }
    }
}
