using AssetRipper.Export.Configuration;
using Sfm.AssetRipper.Services;

namespace Sfm.AssetRipper.Pipeline;

internal sealed record RipperPipelineContext(
    FullConfiguration Settings,
    AssetRipperExportOptions Options);
