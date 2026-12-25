using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Index;
using Sfm.Tools.Services.Unity.Plugins;
using Sfm.Tools.Services.Unity.Shaders;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.Unity;

internal sealed class CommandHandlers(
    CommandFileManager files,
    SerializationService serializer,
    RepoConfigService configService,
    UnityCompileLogParser compileLogParser,
    UnityRebindService rebindService,
    UnityShaderExtractService shaderExtractService,
    UnityComputeExtractService computeExtractService,
    UnityShaderCheckService shaderCheckService,
    UnityShaderMigrateService shaderMigrateService,
    UnityComputeMigrateService computeMigrateService,
    UnityShaderOverrideStore shaderOverrideStore,
    UnityComputeOverrideStore computeOverrideStore,
    UnityAddressablesDecodeService addressablesDecodeService,
    UnityBootstrapService bootstrapService,
    UnityUpgradeService upgradeService,
    UnityPluginFetcher pluginFetcher,
    UnityAssetIndexService assetIndexService,
    ILogger<CommandHandlers> logger)
{
    private readonly CommandFileManager _files = files;
    private readonly SerializationService _serializer = serializer;
    private readonly RepoConfigService _configService = configService;
    private readonly UnityCompileLogParser _compileLogParser = compileLogParser;
    private readonly UnityRebindService _rebindService = rebindService;
    private readonly UnityShaderExtractService _shaderExtractService = shaderExtractService;
    private readonly UnityComputeExtractService _computeExtractService = computeExtractService;
    private readonly UnityShaderCheckService _shaderCheckService = shaderCheckService;
    private readonly UnityShaderMigrateService _shaderMigrateService = shaderMigrateService;
    private readonly UnityComputeMigrateService _computeMigrateService = computeMigrateService;
    private readonly UnityShaderOverrideStore _shaderOverrideStore = shaderOverrideStore;
    private readonly UnityComputeOverrideStore _computeOverrideStore = computeOverrideStore;
    private readonly UnityAddressablesDecodeService _addressablesDecodeService = addressablesDecodeService;
    private readonly UnityBootstrapService _bootstrapService = bootstrapService;
    private readonly UnityUpgradeService _upgradeService = upgradeService;
    private readonly UnityPluginFetcher _pluginFetcher = pluginFetcher;
    private readonly UnityAssetIndexService _assetIndexService = assetIndexService;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public Task<int> BootstrapAsync(
        DirectoryInfo? repoRoot,
        string[] extraConfigFiles,
        string? phase,
        bool? dryRun,
        DirectoryInfo? targetDir,
        bool clean,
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
                clean,
                cancellationToken),
            summary => summary.VerifyCompile is { Succeeded: false } ? 1 : 0);

    public Task<int> UpgradeAsync(
        UnityUpgradeOptions options,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity project upgrade",
            () => _upgradeService.RunAsync(options, cancellationToken),
            summary => summary.Conflicts.Count > 0 ? 1 : 0);

    public Task<int> FetchPluginsAsync(
        DirectoryInfo? repoRoot,
        DirectoryInfo? installRoot,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity plugin fetch",
            () => _pluginFetcher.FetchAsync(repoRoot?.FullName, installRoot?.FullName, cancellationToken));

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
                    var required = repoRoot is not null || dataDir is null;
                    try
                    {
                        resolvedRoot = _configService.FindRepoRoot(repoRoot?.FullName ?? dataDir?.FullName);
                    }
                    catch (ConfigUsageException) when (!required)
                    {
                    }
                }

                var resolvedDataDir = dataDir?.FullName
                    ?? Path.Combine(resolvedRoot!, "extracted", "unity-assets", "output");

                string? resolvedIl2CppDb = null;
                if (!noIl2CppDb && il2CppDb is not null)
                {
                    if (!il2CppDb.Exists)
                        throw new FileNotFoundException($"IL2CPP metadata database not found: '{il2CppDb.FullName}'.", il2CppDb.FullName);
                    resolvedIl2CppDb = il2CppDb.FullName;
                }
                else if (!noIl2CppDb && resolvedRoot is not null &&
                         _configService.Load(resolvedRoot) is var config &&
                         config.TryBind<string>("datasets.il2cppDatabase", out var configured) &&
                         !string.IsNullOrWhiteSpace(configured))
                {
                    resolvedIl2CppDb = config.ResolvePath(configured);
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

    public Task<int> ExtractComputesAsync(
        UnityComputeExtractOptions options,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity compute shader extraction",
            () => _computeExtractService.ExtractAsync(options, cancellationToken),
            result => result.DecompiledFailed == 0 ? 0 : 1);

    public Task<int> CheckShaderAsync(
        UnityShaderCheckOptions options,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity shader verification",
            () => _shaderCheckService.CheckAsync(options, cancellationToken),
            result => result.Passed ? 0 : 1);

    public Task<int> CheckComputeAsync(
        UnityComputeCheckOptions options,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity compute shader verification",
            () => _shaderCheckService.CheckComputeAsync(options, cancellationToken),
            result => result.Passed ? 0 : 1);

    public Task<int> DecompileDxbcAsync(
        UnityDecompileDxbcOptions options,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Unity DXBC decompile",
            () => _shaderCheckService.DecompileDxbcAsync(options, cancellationToken),
            result => result.DecompiledOk ? 0 : 1);

    public int MigrateShaders(UnityShaderMigrateOptions options) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity shader override migration",
            () => _shaderMigrateService.Migrate(options));

    public int ScanShaders(DirectoryInfo projectDir, DirectoryInfo? overridesDir, DirectoryInfo? repoRoot) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity project shader scan",
            () =>
            {
                var resolvedOverrides = overridesDir?.FullName;
                if (string.IsNullOrWhiteSpace(resolvedOverrides))
                {
                    try
                    {
                        var config = _configService.Load(repoRoot?.FullName);
                        if (config.TryBind<string>("datasets.reconstructedShadersRoot", out var configured) &&
                            !string.IsNullOrWhiteSpace(configured))
                        {
                            resolvedOverrides = config.ResolvePath(configured);
                        }
                        else
                        {
                            resolvedOverrides = Path.Combine(config.RepoRoot, "extracted", "reconstructed-shaders", "overrides");
                        }
                    }
                    catch (ConfigUsageException)
                    {
                    }
                }

                return _shaderOverrideStore.ScanProjectShaders(projectDir.FullName, resolvedOverrides);
            });

    public int MigrateComputes(UnityComputeMigrateOptions options) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity compute override migration",
            () => _computeMigrateService.Migrate(options));

    public int ScanComputes(DirectoryInfo projectDir, DirectoryInfo? overridesDir, DirectoryInfo? repoRoot) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity project compute shader scan",
            () =>
            {
                var resolvedComputesDir = overridesDir?.FullName;
                if (string.IsNullOrWhiteSpace(resolvedComputesDir))
                {
                    try
                    {
                        var config = _configService.Load(repoRoot?.FullName);
                        if (config.TryBind<string>("datasets.reconstructedShadersRoot", out var configured) &&
                            !string.IsNullOrWhiteSpace(configured))
                        {
                            resolvedComputesDir = UnityComputeOverrideStore.ResolveComputesDirFromShaderOverrides(
                                config.ResolvePath(configured));
                        }
                        else
                        {
                            resolvedComputesDir = Path.Combine(config.RepoRoot, "extracted", "reconstructed-shaders", "computes");
                        }
                    }
                    catch (ConfigUsageException)
                    {
                    }
                }

                return _computeOverrideStore.ScanProjectComputes(projectDir.FullName, resolvedComputesDir);
            });

    public int DecodeAddressables(UnityAddressablesDecodeOptions options) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Unity Addressables decode",
            () => _addressablesDecodeService.Decode(options));
}
