using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Services.Unity;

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

    public int Rebind(UnityRebindOptions options, bool failOnUnresolved)
    {
        try
        {
            var result = _rebindService.Rebind(options);
            _files.Write(_serializer.Serialize(result), "-");
            if (failOnUnresolved && result.ScriptsUnresolved > 0)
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
            var result = _compileLogParser.Parse(logFile.FullName);
            _files.Write(_serializer.Serialize(result), "-");
            return result.TotalErrors == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("Unity log parse failed: {Error}", error.Message);
            return 2;
        }
    }

    public async Task<int> ExtractShadersAsync(
        UnityShaderExtractOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _shaderExtractService.ExtractAsync(options, cancellationToken);
            _files.Write(_serializer.Serialize(result), "-");
            return result.ParseErrors == 0 && result.DecompiledFailed == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("Unity shader extraction failed: {Error}", error.Message);
            return 2;
        }
    }

    public int FixSerializeRefs(UnitySerializeRefFixOptions options)
    {
        try
        {
            var result = _serializeRefFixService.Fix(options);
            _files.Write(_serializer.Serialize(result), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Unity SerializeReference repair failed: {Error}", error.Message);
            return 2;
        }
    }

    public int DecodeAddressables(UnityAddressablesDecodeOptions options)
    {
        try
        {
            var result = _addressablesDecodeService.Decode(options);
            _files.Write(_serializer.Serialize(result), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Unity Addressables decode failed: {Error}", error.Message);
            return 2;
        }
    }
}
