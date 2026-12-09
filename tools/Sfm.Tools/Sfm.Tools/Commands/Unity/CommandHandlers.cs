using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Unity;

internal sealed class CommandHandlers(
    ICommandFileManager files,
    ISerializationService serializer,
    UnityRebindService rebindService,
    ILogger<CommandHandlers> logger)
{
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly UnityRebindService _rebindService = rebindService;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int Rebind(UnityRebindOptions options)
    {
        try
        {
            var result = _rebindService.Rebind(options);
            _files.Write(_serializer.Serialize(result, SerializationFormat.Json), "-");
            if (options.FailOnUnresolved && result.ScriptsUnresolved > 0)
                return 1;
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Unity GUID rebind failed: {Error}", error.Message);
            return 2;
        }
    }

    public int ParseLog(FileInfo logFile)
    {
        try
        {
            var result = UnityPackageTools.ParseUnityCompileLog(logFile.FullName);
            _files.Write(_serializer.Serialize(result, SerializationFormat.Json), "-");
            return result.TotalErrors == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("Unity log parse failed: {Error}", error.Message);
            return 2;
        }
    }
}
