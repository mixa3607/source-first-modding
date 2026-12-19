using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Index;
using Sfm.Tools.Services.Unity.Plugins;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.Unity;

internal sealed class CommandHandlers(
    ICommandFileManager files,
    ISerializationService serializer,
    IRepoConfigService configService,
    IUnityCompileLogParser compileLogParser,
    UnityRebindService rebindService,
    UnityShaderExtractService shaderExtractService,
    UnityAddressablesDecodeService addressablesDecodeService,
    UnityBootstrapService bootstrapService,
    IUnityPluginFetcher pluginFetcher,
    IUnityAssetIndexService assetIndexService,
    ILogger<CommandHandlers> logger)
{
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly IRepoConfigService _configService = configService;
    private readonly IUnityCompileLogParser _compileLogParser = compileLogParser;
    private readonly UnityRebindService _rebindService = rebindService;
    private readonly UnityShaderExtractService _shaderExtractService = shaderExtractService;
    private readonly UnityAddressablesDecodeService _addressablesDecodeService = addressablesDecodeService;
    private readonly UnityBootstrapService _bootstrapService = bootstrapService;
    private readonly IUnityPluginFetcher _pluginFetcher = pluginFetcher;
    private readonly IUnityAssetIndexService _assetIndexService = assetIndexService;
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

    public int BuildAssetIndex(
        DirectoryInfo? dataDir,
        FileInfo? output,
        FileInfo? il2CppDb,
        bool noIl2CppDb,
        DirectoryInfo? repoRoot) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity asset index build",
            () =>
            {
                string? resolvedRoot = null;
                if (dataDir is null || (!noIl2CppDb && il2CppDb is null))
                {
                    if (repoRoot is not null || dataDir is null)
                    {
                        resolvedRoot = _configService.FindRepoRoot(repoRoot?.FullName);
                    }
                    else
                    {
                        try
                        {
                            resolvedRoot = _configService.FindRepoRoot(dataDir.FullName);
                        }
                        catch (ConfigUsageException)
                        {
                            resolvedRoot = null;
                        }
                    }
                }

                var resolvedDataDir = dataDir?.FullName
                    ?? Path.Combine(resolvedRoot!, "extracted", "unity-assets", "output");

                string? resolvedIl2CppDb = null;
                if (!noIl2CppDb)
                {
                    if (il2CppDb is not null)
                    {
                        if (!il2CppDb.Exists)
                            throw new FileNotFoundException($"IL2CPP metadata database not found: '{il2CppDb.FullName}'.", il2CppDb.FullName);
                        resolvedIl2CppDb = il2CppDb.FullName;
                    }
                    else if (resolvedRoot is not null)
                    {
                        var config = _configService.Load(resolvedRoot);
                        if (config.TryBind<string>("datasets.il2cppDatabase", out var configured) &&
                            !string.IsNullOrWhiteSpace(configured))
                        {
                            resolvedIl2CppDb = config.ResolvePath(configured);
                        }
                    }
                }

                return _assetIndexService.Build(resolvedDataDir, output?.FullName, resolvedIl2CppDb);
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

    public int DecodeAddressables(UnityAddressablesDecodeOptions options) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity Addressables decode",
            () => _addressablesDecodeService.Decode(options));
}
