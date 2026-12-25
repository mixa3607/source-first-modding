using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.Services.Addressables;
using Sfm.Tools.Services.Unity.Addressables;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Index;
using Sfm.Tools.Services.Unity.Plugins;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Services.Unity;

public static class UnityServiceRegistration
{
    public static IServiceCollection AddUnityServices(this IServiceCollection services) =>
        services
            .AddSingleton<UnityCompileLogParser>()
            .AddSingleton<UnityProjectFiles>()
            .AddSingleton<UnityScriptIndexer>()
            .AddSingleton<UnityAssetIndexer>()
            .AddSingleton<UnitySpriteRemapService>()
            .AddSingleton<AddressablesCatalogReader>()
            .AddSingleton<AddressablesCatalogResolver>()
            .AddSingleton<UnityShaderDumpParser>()
            .AddSingleton<UnityShaderDecompilerRunner>()
            .AddSingleton<UnityShaderHlslAnnotator>()
            .AddSingleton<UnityShaderOverrideStore>()
            .AddSingleton<UnityComputeOverrideStore>()
            .AddSingleton<UnityBootstrapConfigLoader>()
            .AddSingleton<UnityAudioMixerParamRecoveryService>()
            .AddSingleton<UnityProjectFixesService>()
            .AddSingleton<UnityXrSettingsService>()
            .AddSingleton<UnityBootstrapProcessRunner>()
            .AddSingleton<UnityPackageUnpacker>()
            .AddSingleton<UnityPluginFetcher>()
            .AddSingleton<UnityAssetIndexService>();
}
