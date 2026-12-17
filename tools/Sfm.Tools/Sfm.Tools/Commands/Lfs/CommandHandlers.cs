using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Lfs;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Lfs;

internal sealed class CommandHandlers(
    ILogger<CommandHandlers> logger,
    LfsArchiveService archiveService,
    ISerializationService serialization,
    ICommandFileManager fileManager)
{
    private readonly ILogger<CommandHandlers> _logger = logger;
    private readonly LfsArchiveService _archiveService = archiveService;
    private readonly ISerializationService _serialization = serialization;
    private readonly ICommandFileManager _fileManager = fileManager;

    public int Diff(string? name, string outputPath) =>
        CommandExecution.RunJson(
            _logger,
            _fileManager,
            _serialization,
            "LFS diff",
            () => new LfsCommandResult
            {
                Command = "diff",
                Archives = _archiveService.LoadManifest(name).Select(_archiveService.Diff).ToList(),
            },
            result => result.Archives.All(r => r.Status == "in-sync") ? 0 : 1,
            outputPath,
            overrideOutput: true);

    public int Pack(string? name, bool force, string outputPath) =>
        CommandExecution.RunJson(
            _logger,
            _fileManager,
            _serialization,
            "LFS pack",
            () => new LfsCommandResult
            {
                Command = "pack",
                Archives = _archiveService.LoadManifest(name).Select(e => _archiveService.Pack(e, force)).ToList(),
            },
            outputPath: outputPath,
            overrideOutput: true);

    public int Unpack(string? name, bool clean, string outputPath) =>
        CommandExecution.RunJson(
            _logger,
            _fileManager,
            _serialization,
            "LFS unpack",
            () => new LfsCommandResult
            {
                Command = "unpack",
                Archives = _archiveService.LoadManifest(name).Select(e => _archiveService.Unpack(e, clean)).ToList(),
            },
            outputPath: outputPath,
            overrideOutput: true);
}
