using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.Lower;

internal sealed class CommandHandlers(
    CommandFileManager files,
    SerializationService serializer,
    CSharpLowerService lowerService,
    ILogger<CommandHandlers> logger)
{
    private readonly CommandFileManager _files = files;
    private readonly SerializationService _serializer = serializer;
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
