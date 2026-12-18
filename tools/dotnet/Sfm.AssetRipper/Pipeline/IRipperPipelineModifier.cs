using AssetRipper.Export.PrimaryContent;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Processing;

namespace Sfm.AssetRipper.Pipeline;

internal interface IRipperPipelineModifier
{
    string Name { get; }

    bool IsEnabled(RipperPipelineContext context) => true;

    void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
    }

    void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context)
    {
    }

    void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context)
    {
    }

    void ConfigurePrimaryContent(PrimaryContentExporter exporter, RipperPipelineContext context)
    {
    }

    void OnExportFinished()
    {
    }
}
