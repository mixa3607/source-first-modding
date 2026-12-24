using Microsoft.Extensions.Logging;
using Sfm.Common.CommandLine;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;
using Sfm.Il2Cpp.Services;

namespace Sfm.Il2Cpp.Commands.Export;

internal sealed class CommandHandlers(
    CommandFileManager files,
    SerializationService serializer,
    Il2CppExportService exportService,
    ILogger<CommandHandlers> logger)
{
    private readonly CommandFileManager _files = files;
    private readonly SerializationService _serializer = serializer;
    private readonly Il2CppExportService _exportService = exportService;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int Export(Il2CppExportOptions options, string outputPath) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "IL2CPP metadata export",
            () => _exportService.Export(options),
            outputPath: outputPath,
            overrideOutput: true);
}
