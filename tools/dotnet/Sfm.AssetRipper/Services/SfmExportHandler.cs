using AssetRipper.Export.PrimaryContent;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Processing;
using Sfm.AssetRipper.Pipeline;

namespace Sfm.AssetRipper.Services;

internal sealed class SfmExportHandler(
    RipperPipelineContext context,
    IReadOnlyList<IRipperPipelineModifier> modifiers) : ExportHandler(context.Settings)
{
    private readonly RipperPipelineContext _context = context;
    private readonly IReadOnlyList<IRipperPipelineModifier> _modifiers = modifiers;

    protected override IEnumerable<IAssetProcessor> GetProcessors()
    {
        var processors = base.GetProcessors().ToList();
        foreach (var modifier in _modifiers)
            modifier.ConfigureProcessors(processors, _context);

        return processors;
    }

    protected override void BeforeExport(ProjectExporter projectExporter)
    {
        foreach (var modifier in _modifiers)
            modifier.ConfigureExporters(projectExporter, _context);
    }

    protected override IEnumerable<IPostExporter> GetPostExporters()
    {
        var postExporters = base.GetPostExporters().ToList();
        foreach (var modifier in _modifiers)
            modifier.ConfigurePostExporters(postExporters, _context);

        return postExporters;
    }

    public void ConfigurePrimaryContent(PrimaryContentExporter exporter)
    {
        foreach (var modifier in _modifiers)
            modifier.ConfigurePrimaryContent(exporter, _context);
    }
}
