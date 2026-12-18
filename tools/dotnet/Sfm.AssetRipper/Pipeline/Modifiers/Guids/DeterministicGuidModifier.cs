using AssetRipper.Assets;
using AssetRipper.Assets.Collections;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using AssetRipper.Processing.AudioMixers;
using AssetRipper.SourceGenerated.Classes.ClassID_213;
using AssetRipper.SourceGenerated.Classes.ClassID_240;
using AssetRipper.SourceGenerated.Classes.ClassID_687078895;
using AssetRipper.SourceGenerated.Extensions;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

/// <summary>
/// Assigns deterministic Unity GUIDs to exported assets, scenes, sprites, and audio mixers,
/// optionally carrying over live GUIDs from a previous Unity project baseline.
/// </summary>
internal sealed class DeterministicGuidModifier : IRipperPipelineModifier
{
    private readonly ILogger<DeterministicGuidModifier> _logger;
    private readonly Dictionary<string, int> _spriteNameCounters = new(StringComparer.Ordinal);
    private GuidBaseline? _baseline;
    private AddressablesGuidMap? _addressables;
    private int _sceneGuidCount;
    private int _sceneBaselineCount;
    private int _sceneAddressablesCount;
    private int _spriteIdCount;
    private int _spriteBaselineCount;
    private int _audioMixerGuidCount;

    public DeterministicGuidModifier(ILogger<DeterministicGuidModifier> logger)
    {
        _logger = logger;
    }

    public string Name => "deterministic-guids";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void OnExportStarting(RipperPipelineContext context)
    {
        _sceneGuidCount = 0;
        _sceneBaselineCount = 0;
        _sceneAddressablesCount = 0;
        _spriteIdCount = 0;
        _spriteBaselineCount = 0;
        _audioMixerGuidCount = 0;

        _baseline = !string.IsNullOrWhiteSpace(context.Options.GuidBaselineDir)
            ? GuidBaseline.Load(context.Options.GuidBaselineDir, _logger)
            : null;
        _addressables = context.Addressables;

        SceneDefinition.CustomGuidGenerator = GenerateSceneGuid;
        AudioMixerProcessor.CustomGuidGenerator = GenerateAudioMixerGuid;
        SpriteMetaDataExtensions.CustomSpriteIdGenerator = GenerateSpriteId;
    }

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context) =>
        projectExporter.EventCollectionsCreated += OnCollectionsCreated;

    public void OnExportFinished()
    {
        if (_spriteIdCount > 0)
        {
            _logger.LogInformation(
                "Assigned deterministic SpriteID to {Sprites} sprite(s) ({Baseline} from baseline)",
                _spriteIdCount,
                _spriteBaselineCount);
        }

        SceneDefinition.CustomGuidGenerator = null;
        AudioMixerProcessor.CustomGuidGenerator = null;
        SpriteMetaDataExtensions.CustomSpriteIdGenerator = null;
        _baseline = null;
        _addressables = null;
        _spriteNameCounters.Clear();
    }

    private UnityGuid GenerateSceneGuid(string scenePath)
    {
        var normalizedPath = NormalizePath(scenePath);
        var relUnityPath = normalizedPath.EndsWith(".unity", StringComparison.Ordinal)
            ? normalizedPath
            : $"{normalizedPath}.unity";
        _sceneGuidCount++;

        if (_baseline is not null && _baseline.TryClaimExactPath(relUnityPath, out var baselineGuid))
        {
            _sceneBaselineCount++;
            return baselineGuid;
        }

        if (_addressables is not null && _addressables.TryClaimScene(relUnityPath, out var aaGuid))
        {
            _sceneAddressablesCount++;
            return aaGuid;
        }

        return UnityGuid.Md5Hash($"sfm:scene:v1|{normalizedPath}");
    }

    private UnityGuid GenerateAudioMixerGuid(IAudioMixer mixer, string subKey)
    {
        _audioMixerGuidCount++;
        var mixerKey = BuildPrimaryKey(mixer);
        return UnityGuid.Md5Hash($"sfm:audiomixer:v1|{mixerKey}|{subKey}");
    }

    private string GenerateSpriteId(ISprite sprite, ISpriteAtlas? atlas)
    {
        _spriteIdCount++;
        var texture = sprite.TryGetTexture();
        var textureKey = texture is not null ? BuildPrimaryKey(texture) : "no-texture";
        var spriteName = sprite.Name.String;

        if (_baseline is not null && texture is not null)
        {
            var textureDir = NormalizePath(FileSystem.FixInvalidPathCharacters(texture.GetBestDirectory()));
            var textureStem = NormalizeSanitizedFileName(texture).ToLowerInvariant();
            foreach (var ext in SpriteTextureExtensions)
            {
                var relPath = $"{textureDir}/{textureStem}.{ext}";
                if (_baseline.TryGetSpriteId(relPath, spriteName, out var baselineId))
                {
                    _spriteBaselineCount++;
                    return baselineId;
                }
            }
        }

        var counterKey = $"{textureKey}|{spriteName}";
        _spriteNameCounters.TryGetValue(counterKey, out var occurrence);
        _spriteNameCounters[counterKey] = occurrence + 1;

        var raw = occurrence == 0
            ? $"sfm:sprite:v1|{textureKey}|{spriteName}"
            : $"sfm:sprite:v1|{textureKey}|{spriteName}#{occurrence}";
        return UnityGuid.Md5Hash(raw).ToString();
    }

    private void OnCollectionsCreated(List<IExportCollection> collections)
    {
        var usedGuids = new HashSet<UnityGuid>();

        // Reserve GUIDs that are already fixed before asset GUID assignment (scenes, scripts, etc.).
        for (var i = 0; i < collections.Count; i++)
        {
            if (collections[i] is ExportCollection ec &&
                (ec.PrimaryAsset is null || ec is ManagerExportCollection))
            {
                try
                {
                    var existing = ec.GUID;
                    if (!existing.IsZero)
                        usedGuids.Add(existing);
                }
                catch (NotSupportedException)
                {
                    // Some ExportCollection implementations do not expose a single GUID.
                }
            }
        }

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

        var uniqueCount = uniqueGroups.Count;
        var collidingCount = 0;
        var collidingGroupCount = collidingGroups.Count;
        var baselineMatchedCount = 0;
        var addressablesMatchedCount = 0;
        var rehashedCount = 0;

        // Pass 0a: Claim exact Addressables OriginalPath matches across ALL entries (unique + colliding)
        // before any fuzzy stem/disk-path lookup runs, preventing fuzzy matches from stealing exact ones.
        if (_addressables is not null)
        {
            foreach (var entry in entries)
            {
                if (_addressables.TryClaimByOriginalPath(entry.Asset, out var aaGuid))
                {
                    entry.StatelessGuid = aaGuid;
                    entry.FromAddressables = true;
                }
            }

            // Pass 0b: Compatible Addressables disk-path/stem fallback for remaining unique entries.
            foreach (var entry in uniqueGroups)
            {
                if (!entry.FromAddressables && _addressables.TryClaimByDiskPath(entry.DiskGroupKey, out var aaGuid))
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
            if (_baseline is null)
                continue;

            foreach (var slot in _baseline.GetUnclaimedSlots(entry.DiskGroupKey))
            {
                if (slot.Guid == entry.StatelessGuid && _baseline.TryClaim(slot.Guid))
                {
                    var guid = EnsureUniqueGuid(slot.Guid, entry.PrimaryKey, usedGuids, ref rehashedCount);
                    entry.AssignedGuid = guid;
                    entry.MatchedBaselineSlot = slot.SlotIndex;
                    entry.Collection.SetGuid(guid);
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
            if (_baseline is not null && _baseline.TryClaimExactPath(entry.DiskGroupKey, out var baselineGuid))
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

            guid = EnsureUniqueGuid(guid, entry.PrimaryKey, usedGuids, ref rehashedCount);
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

            // Reconcile against baseline per DiskGroupKey (entries sharing a PrimaryKey may have
            // different export extensions such as .txt vs .bytes or .wav vs .ogg).
            var assigned = new bool[group.Count];
            if (_baseline is not null)
            {
                var slotsByDiskKey = new Dictionary<string, List<GuidBaseline.BaselineSlot>>(StringComparer.Ordinal);
                var slotLookupByDiskKey = new Dictionary<string, Dictionary<UnityGuid, GuidBaseline.BaselineSlot>>(StringComparer.Ordinal);

                foreach (var entry in group)
                {
                    if (!slotsByDiskKey.ContainsKey(entry.DiskGroupKey))
                    {
                        var slots = _baseline.GetUnclaimedSlots(entry.DiskGroupKey).ToList();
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
                    if (slotLookup.TryGetValue(candidate, out var slot) && _baseline.TryClaim(slot.Guid))
                    {
                        var guid = EnsureUniqueGuid(slot.Guid, group[i].PrimaryKey, usedGuids, ref rehashedCount);
                        group[i].AssignedGuid = guid;
                        group[i].MatchedBaselineSlot = slot.SlotIndex;
                        group[i].Collection.SetGuid(guid);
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
                        if (_baseline.TryClaim(slot.Guid))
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
                    var guid = EnsureUniqueGuid(slot.Guid, group[i].PrimaryKey, usedGuids, ref rehashedCount);
                    group[i].AssignedGuid = guid;
                    group[i].MatchedBaselineSlot = slot.SlotIndex;
                    group[i].Collection.SetGuid(guid);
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

                var guid = EnsureUniqueGuid(group[i].StatelessGuid, group[i].PrimaryKey, usedGuids, ref rehashedCount);
                group[i].AssignedGuid = guid;
                group[i].Collection.SetGuid(guid);
            }
        }

        // Stabilize export order within disk-path collision groups so _0/_1 suffixes stay stable.
        StabilizeDiskCollisionOrder(collections, entries);

        _logger.LogInformation(
            "Assigned deterministic GUIDs to {Total} asset(s) ({Unique} unique, {Colliding} in {Groups} collision group(s), {Baseline} from baseline, {Addressables} from Addressables, {Rehashed} rehashed); scenes={Scenes} (baseline={SceneBaseline}, addressables={SceneAddressables}), audioMixer={AudioMixer}",
            entries.Count,
            uniqueCount,
            collidingCount,
            collidingGroupCount,
            baselineMatchedCount,
            addressablesMatchedCount,
            rehashedCount,
            _sceneGuidCount,
            _sceneBaselineCount,
            _sceneAddressablesCount,
            _audioMixerGuidCount);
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

    private UnityGuid EnsureUniqueGuid(
        UnityGuid candidate,
        string seed,
        HashSet<UnityGuid> usedGuids,
        ref int rehashedCount)
    {
        if (!candidate.IsZero && usedGuids.Add(candidate))
            return candidate;

        var attempt = 0;
        while (true)
        {
            attempt++;
            var next = UnityGuid.Md5Hash($"sfm:collision:v1|{seed}|{candidate}|{attempt}");
            if (!next.IsZero && usedGuids.Add(next))
            {
                rehashedCount++;
                _logger.LogWarning(
                    "Resolved GUID collision for {Seed} after {Attempt} rehash(es): {Guid}",
                    seed,
                    attempt,
                    next);
                return next;
            }
        }
    }

    private static string BuildPrimaryKey(IUnityObjectBase asset)
    {
        var dir = NormalizePath(FileSystem.FixInvalidPathCharacters(asset.GetBestDirectory()));
        var name = NormalizeSanitizedFileName(asset).ToLowerInvariant();
        return $"{asset.ClassID}|{dir}|{name}";
    }

    private static string BuildDiskGroupKey(IUnityObjectBase asset, string exportExtension)
    {
        var dir = NormalizePath(FileSystem.FixInvalidPathCharacters(asset.GetBestDirectory()));
        var stem = NormalizeSanitizedFileName(asset).ToLowerInvariant();
        var ext = exportExtension.TrimStart('.').ToLowerInvariant();
        return $"{dir}/{stem}.{ext}";
    }

    private static string NormalizeSanitizedFileName(IUnityObjectBase asset)
    {
        var name = asset.GetBestName();
        name = FileSystem.RemoveCloneSuffixes(name);
        name = FileSystem.RemoveInstanceSuffixes(name);
        name = name.Trim();
        return string.IsNullOrEmpty(name)
            ? asset.ClassName
            : FileSystem.FixInvalidFileNameCharacters(name);
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().Trim('/').ToLowerInvariant();

    private static readonly string[] SpriteTextureExtensions = ["png", "tga", "jpg", "jpeg", "exr", "bmp", "texture2d"];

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
