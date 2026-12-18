using AssetRipper.Assets;
using AssetRipper.Assets.Collections;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.IO.Files;
using AssetRipper.IO.Files.SerializedFiles;
using AssetRipper.SourceGenerated.Classes.ClassID_128;
using AssetRipper.SourceGenerated.Classes.ClassID_21;
using AssetRipper.SourceGenerated.Classes.ClassID_28;
using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Classes.ClassID_49;
using AssetRipper.SourceGenerated.Classes.ClassID_83;
using Microsoft.Extensions.Logging;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Deduplicates content-identical pure-data single-asset collections (textures, meshes,
/// materials, shaders, audio clips, fonts, text assets, animation clips, physics materials)
/// before GUID assignment, redirecting duplicates to a deterministically chosen canonical
/// collection without breaking any references or <c>Resources/</c> load paths.
/// </summary>
internal sealed class AssetDeduplicationModifier(ILogger<AssetDeduplicationModifier> logger) : IRipperPipelineModifier
{
    private static readonly HashSet<string> DeduplicableClassNames = new(StringComparer.Ordinal)
    {
        "Texture2D",
        "Cubemap",
        "RenderTexture",
        "Mesh",
        "AudioClip",
        "Shader",
        "Material",
        "TextAsset",
        "Font",
        "AnimationClip",
        "PhysicMaterial",
        "PhysicsMaterial2D",
    };

    private readonly ILogger<AssetDeduplicationModifier> _logger = logger;

    public string Name => "asset-deduplication";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context) =>
        projectExporter.EventCollectionsCreated += OnCollectionsCreated;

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

            // Only deduplicate single-asset collections (skip Texture2D + Sprite bundles, etc.).
            if (!IsSingleAssetCollection(ec))
                continue;

            var bucketKey = BuildPreBucketKey(asset);
            if (!buckets.TryGetValue(bucketKey, out var list))
            {
                list = [];
                buckets[bucketKey] = list;
            }

            list.Add(new Candidate(i, ec, asset));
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
                var fp = $"{candidate.Asset.ClassID}:{AssetIdentityFingerprint.Compute(candidate.Collection)}";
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
                mergedGroups++;

                for (var i = 1; i < group.Count; i++)
                {
                    var dup = group[i];
                    collections[dup.ListIndex] = new CanonicalRedirectExportCollection(
                        canonical.Collection,
                        canonical.Asset,
                        dup.Asset);
                    redirectedCount++;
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

    private static bool IsSingleAssetCollection(ExportCollection collection)
    {
        var count = 0;
        foreach (var _ in collection.Assets)
        {
            count++;
            if (count > 1)
                return false;
        }

        return count == 1;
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
            IMaterial mat => $"{asset.ClassID}|{nameLower}|{mat.Shader_C21P?.Name.String ?? string.Empty}",
            _ => $"{asset.ClassID}|{nameLower}",
        };
    }

    private static int CompareCanonicalPreference(Candidate a, Candidate b)
    {
        // Prefer assets that have an explicit OriginalPath, then AssetBundleName, then deterministic path/name order.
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
        IUnityObjectBase Asset);

    /// <summary>
    /// Redirects a deduplicated asset to its canonical <see cref="ExportCollection"/> dynamically,
    /// reading <see cref="ExportCollection.GUID"/> at export time so later GUID assignment
    /// (e.g. <see cref="DeterministicGuidModifier"/>) is automatically reflected.
    /// </summary>
    private sealed class CanonicalRedirectExportCollection(
        ExportCollection canonical,
        IUnityObjectBase canonicalAsset,
        IUnityObjectBase duplicateAsset) : IExportCollection
    {
        private readonly ExportCollection _canonical = canonical;
        private readonly IUnityObjectBase _canonicalAsset = canonicalAsset;
        private readonly IUnityObjectBase _duplicateAsset = duplicateAsset;

        public AssetCollection File => _duplicateAsset.Collection;
        public TransferInstructionFlags Flags => _duplicateAsset.Collection.Flags;
        public IEnumerable<IUnityObjectBase> Assets => [_duplicateAsset];
        public bool Exportable => false;
        public string Name => _duplicateAsset.GetBestName();

        public bool Export(IExportContainer container, string projectDirectory, FileSystem fileSystem) =>
            throw new NotSupportedException();

        public bool Contains(IUnityObjectBase asset) =>
            asset.AssetInfo == _duplicateAsset.AssetInfo;

        public long GetExportID(IExportContainer container, IUnityObjectBase asset) =>
            _canonical.GetExportID(container, _canonicalAsset);

        public MetaPtr CreateExportPointer(IExportContainer container, IUnityObjectBase asset, bool isLocal) =>
            _canonical.CreateExportPointer(container, _canonicalAsset, isLocal: false);
    }
}
