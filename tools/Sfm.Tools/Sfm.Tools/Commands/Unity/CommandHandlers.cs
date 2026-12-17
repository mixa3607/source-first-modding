using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Unity;

internal sealed class CommandHandlers(
    ICommandFileManager files,
    ISerializationService serializer,
    IUnityCompileLogParser compileLogParser,
    UnityRebindService rebindService,
    UnityShaderExtractService shaderExtractService,
    UnitySerializeRefFixService serializeRefFixService,
    UnityAddressablesDecodeService addressablesDecodeService,
    ILogger<CommandHandlers> logger)
{
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly IUnityCompileLogParser _compileLogParser = compileLogParser;
    private readonly UnityRebindService _rebindService = rebindService;
    private readonly UnityShaderExtractService _shaderExtractService = shaderExtractService;
    private readonly UnitySerializeRefFixService _serializeRefFixService = serializeRefFixService;
    private readonly UnityAddressablesDecodeService _addressablesDecodeService = addressablesDecodeService;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int Rebind(UnityRebindOptions options, bool failOnUnresolved) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity GUID rebind",
            () => _rebindService.Rebind(options),
            result => failOnUnresolved && result.ScriptsUnresolved > 0 ? 1 : 0);

    public int ParseLog(FileInfo logFile) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity log parse",
            () => _compileLogParser.Parse(logFile.FullName),
            result => result.TotalErrors == 0 ? 0 : 1);

    public Task<int> ExtractShadersAsync(
        UnityShaderExtractOptions options,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity shader extraction",
            () => _shaderExtractService.ExtractAsync(options, cancellationToken),
            result => result.ParseErrors == 0 && result.DecompiledFailed == 0 ? 0 : 1);

    public int FixSerializeRefs(UnitySerializeRefFixOptions options) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity SerializeReference repair",
            () => _serializeRefFixService.Fix(options));

    public int DecodeAddressables(UnityAddressablesDecodeOptions options) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity Addressables decode",
            () => _addressablesDecodeService.Decode(options));
}
