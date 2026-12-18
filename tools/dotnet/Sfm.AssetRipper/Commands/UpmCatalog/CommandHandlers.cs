using Microsoft.Extensions.Logging;
using Sfm.AssetRipper.Pipeline.Modifiers.Upm;
using Sfm.Common.CommandLine;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;

namespace Sfm.AssetRipper.Commands.UpmCatalog;

internal sealed class CommandHandlers(
    ICommandFileManager files,
    ISerializationService serializer,
    UpmCatalogBuilder builder,
    ILogger<CommandHandlers> logger)
{
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly UpmCatalogBuilder _builder = builder;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public Task<int> BuildAsync(
        UpmCatalogBuildOptions options,
        string outputPath,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Build UPM catalog",
            () => _builder.BuildAsync(options, cancellationToken),
            outputPath: outputPath,
            overrideOutput: true);
}
