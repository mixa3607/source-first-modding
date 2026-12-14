using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Lfs;

public sealed class CommandHandlers
{
    private readonly ILogger<CommandHandlers> _logger;
    private readonly LfsArchiveService _archiveService;
    private readonly ISerializationService _serialization;
    private readonly ICommandFileManager _fileManager;

    public CommandHandlers(
        ILogger<CommandHandlers> logger,
        LfsArchiveService archiveService,
        ISerializationService serialization,
        ICommandFileManager fileManager)
    {
        _logger = logger;
        _archiveService = archiveService;
        _serialization = serialization;
        _fileManager = fileManager;
    }

    public int Diff(string? name, string outputPath)
    {
        try
        {
            var entries = _archiveService.LoadManifest(name);
            var results = entries.Select(_archiveService.Diff).ToList();

            WriteResult(new LfsCommandResult
            {
                Command = "diff",
                Archives = results,
            }, outputPath);

            var allInSync = results.All(r => r.Status == "in-sync");
            return allInSync ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("LFS diff failed: {Error}", error.Message);
            return 2;
        }
    }

    public int Pack(string? name, bool force, string outputPath)
    {
        try
        {
            var entries = _archiveService.LoadManifest(name);
            var results = entries.Select(e => _archiveService.Pack(e, force)).ToList();

            WriteResult(new LfsCommandResult
            {
                Command = "pack",
                Archives = results,
            }, outputPath);

            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("LFS pack failed: {Error}", error.Message);
            return 2;
        }
    }

    public int Unpack(string? name, bool clean, string outputPath)
    {
        try
        {
            var entries = _archiveService.LoadManifest(name);
            var results = entries.Select(e => _archiveService.Unpack(e, clean)).ToList();

            WriteResult(new LfsCommandResult
            {
                Command = "unpack",
                Archives = results,
            }, outputPath);

            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("LFS unpack failed: {Error}", error.Message);
            return 2;
        }
    }

    private void WriteResult(LfsCommandResult result, string outputPath)
    {
        _logger.LogDebug("Writing LFS command result for {Command}", result.Command);
        var json = _serialization.Serialize(result);
        _fileManager.Write(json, outputPath, overrideOutput: true);
    }
}
