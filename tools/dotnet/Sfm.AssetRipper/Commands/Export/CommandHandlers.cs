using Microsoft.Extensions.Logging;
using Sfm.AssetRipper.Services;
using Sfm.Common.CommandLine;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;

namespace Sfm.AssetRipper.Commands.Export;

internal sealed class CommandHandlers(
    ICommandFileManager files,
    ISerializationService serializer,
    AssetRipperExportService exportService,
    ILogger<CommandHandlers> logger)
{
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly AssetRipperExportService _exportService = exportService;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int Export(AssetRipperExportOptions options, string outputPath) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "AssetRipper export",
            () => _exportService.Export(options),
            outputPath: outputPath,
            overrideOutput: true);
}
