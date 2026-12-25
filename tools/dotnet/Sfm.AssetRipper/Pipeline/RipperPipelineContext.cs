using AssetRipper.Assets;
using AssetRipper.Export.Configuration;
using AssetRipper.Primitives;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;
using Sfm.AssetRipper.Services;

namespace Sfm.AssetRipper.Pipeline;

internal sealed record RipperPipelineContext(
    FullConfiguration Settings,
    AssetRipperExportOptions Options)
{
    public AddressablesGuidMap? Addressables { get; set; }

    /// <summary>
    /// Duplicate leaf assets redirected to a canonical asset during Unity project export.
    /// </summary>
    public HashSet<IUnityObjectBase> DeduplicatedAssets { get; } = [];

    /// <summary>
    /// Deterministic Unity GUID assigned to each exported primary asset (and prefab hierarchy).
    /// </summary>
    public Dictionary<IUnityObjectBase, UnityGuid> AssetGuids { get; } = [];

    /// <summary>
    /// Deterministic collision subdirectory (<c>&lt;guidPrefix&gt;</c>) assigned to each colliding asset
    /// during Unity project export, shared with <c>PrimaryContentExporter</c> for 1:1 path parity.
    /// </summary>
    public Dictionary<IUnityObjectBase, string> CollisionSubdirectories { get; } = [];
}
