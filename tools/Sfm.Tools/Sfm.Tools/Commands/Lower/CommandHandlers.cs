using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Lower;

internal sealed class CommandHandlers(
    ICommandFileManager files,
    ISerializationService serializer,
    CSharpLowerService lowerService,
    ILogger<CommandHandlers> logger)
{
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly CSharpLowerService _lowerService = lowerService;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int Lower(
        DirectoryInfo inputDir,
        DirectoryInfo outputDir,
        string langVersion,
        DirectoryInfo? dummyDllDir,
        string? assemblyName)
    {
        try
        {
            var result = _lowerService.Lower(inputDir.FullName, outputDir.FullName, langVersion, dummyDllDir?.FullName, assemblyName);
            _files.Write(_serializer.Serialize(result, SerializationFormat.Json), "-");
            return result.Passed ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("C# lowering failed: {Error}", error.Message);
            return 2;
        }
    }
}
