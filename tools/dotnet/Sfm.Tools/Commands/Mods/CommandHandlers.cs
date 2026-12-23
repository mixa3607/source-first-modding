using Microsoft.Extensions.Logging;
using Sfm.Common.CommandLine;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Mods;

namespace Sfm.Tools.Commands.Mods;

internal sealed class CommandHandlers(
    ILogger<CommandHandlers> logger,
    ModRefsService modRefsService,
    SerializationService serialization,
    CommandFileManager fileManager)
{
    private readonly ILogger<CommandHandlers> _logger = logger;
    private readonly ModRefsService _modRefsService = modRefsService;
    private readonly SerializationService _serialization = serialization;
    private readonly CommandFileManager _fileManager = fileManager;

    public int PackRefs(PackRefsOptions options, string outputPath) =>
        CommandExecution.RunJson(
            _logger,
            _fileManager,
            _serialization,
            "Mods pack-refs",
            () => _modRefsService.PackRefs(options),
            outputPath: outputPath,
            overrideOutput: true);

    public int Sync(SyncModsOptions options, string outputPath) =>
        CommandExecution.RunJson(
            _logger,
            _fileManager,
            _serialization,
            "Mods sync",
            () => _modRefsService.Sync(options),
            outputPath: outputPath,
            overrideOutput: true);
}
