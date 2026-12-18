using AssetRipper.Export.Configuration;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;
using Sfm.AssetRipper.Services;

namespace Sfm.AssetRipper.Pipeline;

internal sealed record RipperPipelineContext(
    FullConfiguration Settings,
    AssetRipperExportOptions Options)
{
    public AddressablesGuidMap? Addressables { get; set; }
}
