using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Utils.CommandLine;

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
        string? assemblyName) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "C# lowering",
            () => _lowerService.Lower(inputDir.FullName, outputDir.FullName, langVersion, dummyDllDir?.FullName, assemblyName),
            result => result.Passed ? 0 : 1);
}
