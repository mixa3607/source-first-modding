using AssetRipper.Export.PrimaryContent;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Processing;

namespace Sfm.AssetRipper.Pipeline;

internal interface IRipperPipelineModifier
{
    string Name { get; }

    bool IsEnabled(RipperPipelineContext context) => true;

    void OnExportStarting(RipperPipelineContext context)
    {
    }

    void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
    }

    void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context)
    {
    }

    void ConfigurePrimaryContentExporter(PrimaryContentExporter primaryExporter, RipperPipelineContext context)
    {
    }

    void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context)
    {
    }

    void OnExportFinished()
    {
    }
}
