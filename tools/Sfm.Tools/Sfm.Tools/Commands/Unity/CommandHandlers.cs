using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Config;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Plugins;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Unity;

internal sealed class CommandHandlers(
    ICommandFileManager files,
    ISerializationService serializer,
    IRepoConfigService configService,
    IUnityCompileLogParser compileLogParser,
    UnityRebindService rebindService,
    UnityShaderExtractService shaderExtractService,
    UnitySerializeRefFixService serializeRefFixService,
    UnityAddressablesDecodeService addressablesDecodeService,
    UnityBootstrapService bootstrapService,
    IUnityPluginFetcher pluginFetcher,
    ILogger<CommandHandlers> logger)
{
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly IRepoConfigService _configService = configService;
    private readonly IUnityCompileLogParser _compileLogParser = compileLogParser;
    private readonly UnityRebindService _rebindService = rebindService;
    private readonly UnityShaderExtractService _shaderExtractService = shaderExtractService;
    private readonly UnitySerializeRefFixService _serializeRefFixService = serializeRefFixService;
    private readonly UnityAddressablesDecodeService _addressablesDecodeService = addressablesDecodeService;
    private readonly UnityBootstrapService _bootstrapService = bootstrapService;
    private readonly IUnityPluginFetcher _pluginFetcher = pluginFetcher;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public Task<int> BootstrapAsync(
        DirectoryInfo? repoRoot,
        string[] extraConfigFiles,
        string? phase,
        bool? dryRun,
        DirectoryInfo? targetDir,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity project bootstrap",
            () => _bootstrapService.RunAsync(
                repoRoot?.FullName,
                extraConfigFiles,
                phase,
                dryRun,
                targetDir?.FullName,
                cancellationToken),
            summary => summary.VerifyCompile is { } vc && (vc.UnityExitCode != 0 || vc.Errors > 0) ? 1 : 0);

    public Task<int> FetchPluginsAsync(
        DirectoryInfo? repoRoot,
        FileInfo? manifest,
        DirectoryInfo? installRoot,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity plugin fetch",
            () =>
            {
                var manifestPath = manifest?.FullName
                    ?? Path.Combine(_configService.FindRepoRoot(repoRoot?.FullName), "vendor", "unity-plugins", "plugins.yaml");
                var targetInstallRoot = installRoot?.FullName
                    ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manifestPath))!, "install");
                return _pluginFetcher.FetchAsync(manifestPath, targetInstallRoot, cancellationToken);
            });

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
