using AssetRipper.Assets;
using AssetRipper.Assets.Collections;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.Export.UnityProjects.Textures;
using AssetRipper.IO.Files;
using AssetRipper.IO.Files.SerializedFiles;
using AssetRipper.Processing.Textures;
using AssetRipper.SourceGenerated.Classes.ClassID_128;
using AssetRipper.SourceGenerated.Classes.ClassID_28;
using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Classes.ClassID_49;
using AssetRipper.SourceGenerated.Classes.ClassID_83;
using Microsoft.Extensions.Logging;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Deduplicates content-identical pure-data leaf collections (textures without sprites,
/// meshes, shaders, compute shaders, audio clips, fonts, text assets, physics materials, avatars)
/// before GUID assignment, redirecting duplicates to a deterministically chosen canonical
/// collection without breaking references, <c>Resources/</c> load paths, or distinct
/// Addressables catalog entries.
/// </summary>
internal sealed class AssetDeduplicationModifier(ILogger<AssetDeduplicationModifier> logger) : IRipperPipelineModifier
{
    // Pure leaf data types only (no Material/AnimationClip/RenderTexture whose shallow PPtrs could falsely merge).
    private static readonly HashSet<string> DeduplicableClassNames = new(StringComparer.Ordinal)
    {
        "Texture2D",
        "Cubemap",
        "Mesh",
        "AudioClip",
        "Shader",
        "ComputeShader",
        "TextAsset",
        "Font",
        "PhysicMaterial",
        "PhysicsMaterial2D",
        "Avatar",
    };

    private readonly ILogger<AssetDeduplicationModifier> _logger = logger;
    private AddressablesGuidMap? _addressables;

    public string Name => "asset-deduplication";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void OnExportStarting(RipperPipelineContext context) =>
        _addressables = context.Addressables;

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context) =>
        projectExporter.EventCollectionsCreated += OnCollectionsCreated;

    public void OnExportFinished() => _addressables = null;

    private void OnCollectionsCreated(List<IExportCollection> collections)
    {
        var buckets = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);

        for (var i = 0; i < collections.Count; i++)
        {
            var raw = collections[i];
            if (!raw.Exportable ||
                raw is not ExportCollection ec ||
                ec is ManagerExportCollection ||
                ec.PrimaryAsset is null)
            {
                continue;
            }

            var asset = ec.PrimaryAsset;
            if (!DeduplicableClassNames.Contains(asset.ClassName))
                continue;

            // Never collapse Resources/ assets: distinct Resources paths may be loaded independently by path.
            if (IsUnderResources(asset.GetBestDirectory()))
                continue;

            // Only deduplicate single-asset collections (plus Texture2D with an empty SpriteInformationObject wrapper).
            if (!TryGetDeduplicableAssets(ec, out var assets))
                continue;

            var hasAddressables = _addressables is not null &&
                                  _addressables.HasEntryForAsset(asset, ec.PrimaryExportExtension ?? "asset");

            var bucketKey = BuildPreBucketKey(asset);
            if (!buckets.TryGetValue(bucketKey, out var list))
            {
                list = [];
                buckets[bucketKey] = list;
            }

            list.Add(new Candidate(i, ec, asset, assets, hasAddressables));
        }

        var mergedGroups = 0;
        var redirectedCount = 0;

        foreach (var bucket in buckets.Values)
        {
            if (bucket.Count < 2)
                continue;

            var byFingerprint = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
            foreach (var candidate in bucket)
            {
                if (!AssetIdentityFingerprint.TryCompute(candidate.Collection, out var contentHash))
                    continue;

                var fp = $"{candidate.Asset.ClassID}:{contentHash}";
                if (!byFingerprint.TryGetValue(fp, out var group))
                {
                    group = [];
                    byFingerprint[fp] = group;
                }

                group.Add(candidate);
            }

            foreach (var group in byFingerprint.Values)
            {
                if (group.Count < 2)
                    continue;

                group.Sort(CompareCanonicalPreference);
                var canonical = group[0];
                var groupRedirected = 0;

                for (var i = 1; i < group.Count; i++)
                {
                    var dup = group[i];

                    // Preserve every distinct Addressables-addressed asset so string m_AssetGUID lookups never break.
                    if (dup.HasAddressablesEntry)
                        continue;

                    collections[dup.ListIndex] = new CanonicalRedirectExportCollection(
                        canonical.Collection,
                        canonical.Asset,
                        dup.Asset,
                        dup.Assets);
                    groupRedirected++;
                }

                if (groupRedirected > 0)
                {
                    mergedGroups++;
                    redirectedCount += groupRedirected;
                }
            }
        }

        if (redirectedCount > 0)
        {
            _logger.LogInformation(
                "Deduplicated {Duplicates} content-identical asset(s) into {Groups} canonical asset(s)",
                redirectedCount,
                mergedGroups);
        }
    }

    private static bool TryGetDeduplicableAssets(ExportCollection collection, out IReadOnlyList<IUnityObjectBase> assets)
    {
        var list = new List<IUnityObjectBase>(2);
        foreach (var asset in collection.Assets)
        {
            list.Add(asset);
            if (list.Count > 2)
            {
                assets = [];
                return false;
            }
        }

        if (list.Count == 1)
        {
            assets = list;
            return true;
        }

        // SpriteProcessor attaches a synthetic SpriteInformationObject to every Texture2D even when Sprites.Count == 0.
        if (list.Count == 2 &&
            collection is TextureExportCollection &&
            list.Any(static a => a is SpriteInformationObject { Sprites.Count: 0 }))
        {
            assets = list;
            return true;
        }

        assets = [];
        return false;
    }

    private static bool IsUnderResources(string directory)
    {
        var normalized = directory.Replace('\\', '/').Trim('/').ToLowerInvariant();
        return normalized.Equals("assets/resources", StringComparison.Ordinal) ||
               normalized.StartsWith("assets/resources/", StringComparison.Ordinal) ||
               normalized.Contains("/resources/", StringComparison.Ordinal) ||
               normalized.EndsWith("/resources", StringComparison.Ordinal);
    }

    private static string BuildPreBucketKey(IUnityObjectBase asset)
    {
        var nameLower = asset.GetBestName().Trim().ToLowerInvariant();
        return asset switch
        {
            ITexture2D tex => $"{asset.ClassID}|{nameLower}|{tex.Width_C28}x{tex.Height_C28}|{tex.Format_C28}|{tex.LightmapFormat_C28}",
            IAudioClip audio => $"{asset.ClassID}|{nameLower}|{audio.Channels}|{audio.Frequency}|{audio.CompressionFormat}",
            ITextAsset text => $"{asset.ClassID}|{nameLower}|{text.Script_C49.Data.Length}",
            IFont font => $"{asset.ClassID}|{nameLower}|{font.FontData.Length}",
            IShader shader => $"{asset.ClassID}|{(shader.Has_ParsedForm() ? shader.ParsedForm.Name_R.String : shader.Name_R.String)}",
            _ => $"{asset.ClassID}|{nameLower}",
        };
    }

    private static int CompareCanonicalPreference(Candidate a, Candidate b)
    {
        // Prefer Addressables-tracked assets first, then explicit OriginalPath, then AssetBundleName, then deterministic order.
        if (a.HasAddressablesEntry != b.HasAddressablesEntry)
            return a.HasAddressablesEntry ? -1 : 1;

        var aHasOrig = !string.IsNullOrEmpty(a.Asset.OriginalPath);
        var bHasOrig = !string.IsNullOrEmpty(b.Asset.OriginalPath);
        if (aHasOrig != bHasOrig)
            return aHasOrig ? -1 : 1;

        var aHasBundle = !string.IsNullOrEmpty(a.Asset.AssetBundleName);
        var bHasBundle = !string.IsNullOrEmpty(b.Asset.AssetBundleName);
        if (aHasBundle != bHasBundle)
            return aHasBundle ? -1 : 1;

        var cmp = string.CompareOrdinal(
            a.Asset.GetBestDirectory().Replace('\\', '/').ToLowerInvariant(),
            b.Asset.GetBestDirectory().Replace('\\', '/').ToLowerInvariant());
        if (cmp != 0)
            return cmp;

        cmp = string.CompareOrdinal(
            a.Asset.GetBestName().ToLowerInvariant(),
            b.Asset.GetBestName().ToLowerInvariant());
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

    private readonly record struct Candidate(
        int ListIndex,
        ExportCollection Collection,
        IUnityObjectBase Asset,
        IReadOnlyList<IUnityObjectBase> Assets,
        bool HasAddressablesEntry);

    /// <summary>
    /// Redirects a deduplicated asset to its canonical <see cref="ExportCollection"/> dynamically,
    /// reading <see cref="ExportCollection.GUID"/> at export time so later GUID assignment
    /// (e.g. <see cref="DeterministicGuidModifier"/>) is automatically reflected.
    /// </summary>
    private sealed class CanonicalRedirectExportCollection(
        ExportCollection canonical,
        IUnityObjectBase canonicalAsset,
        IUnityObjectBase duplicatePrimary,
        IReadOnlyList<IUnityObjectBase> duplicateAssets) : IExportCollection
    {
        private readonly ExportCollection _canonical = canonical;
        private readonly IUnityObjectBase _canonicalAsset = canonicalAsset;
        private readonly IUnityObjectBase _duplicatePrimary = duplicatePrimary;
        private readonly IReadOnlyList<IUnityObjectBase> _duplicateAssets = duplicateAssets;

        public AssetCollection File => _duplicatePrimary.Collection;
        public TransferInstructionFlags Flags => _duplicatePrimary.Collection.Flags;
        public IEnumerable<IUnityObjectBase> Assets => _duplicateAssets;
        public bool Exportable => false;
        public string Name => _duplicatePrimary.GetBestName();

        public bool Export(IExportContainer container, string projectDirectory, FileSystem fileSystem) =>
            throw new NotSupportedException();

        public bool Contains(IUnityObjectBase asset)
        {
            for (var i = 0; i < _duplicateAssets.Count; i++)
            {
                if (_duplicateAssets[i].AssetInfo == asset.AssetInfo)
                    return true;
            }

            return false;
        }

        public long GetExportID(IExportContainer container, IUnityObjectBase asset) =>
            _canonical.GetExportID(container, _canonicalAsset);

        public MetaPtr CreateExportPointer(IExportContainer container, IUnityObjectBase asset, bool isLocal) =>
            _canonical.CreateExportPointer(container, _canonicalAsset, isLocal: false);
    }
}
