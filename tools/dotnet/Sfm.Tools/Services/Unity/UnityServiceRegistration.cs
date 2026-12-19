using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.Services.Addressables;
using Sfm.Tools.Services.Unity.Addressables;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Plugins;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Services.Unity;

public static class UnityServiceRegistration
{
    public static IServiceCollection AddUnityServices(this IServiceCollection services) =>
        services
            .AddSingleton<IUnityCompileLogParser, UnityCompileLogParser>()
            .AddSingleton<IUnityProjectFiles, UnityProjectFiles>()
            .AddSingleton<IUnityScriptIndexer, UnityScriptIndexer>()
            .AddSingleton<IUnityAssetIndexer, UnityAssetIndexer>()
            .AddSingleton<IAddressablesCatalogReader, AddressablesCatalogReader>()
            .AddSingleton<IAddressablesCatalogResolver, AddressablesCatalogResolver>()
            .AddSingleton<IAddressablesGuidRemapper, AddressablesGuidRemapper>()
            .AddSingleton<IUnityShaderDumpParser, UnityShaderDumpParser>()
            .AddSingleton<IUnityShaderDecompilerRunner, UnityShaderDecompilerRunner>()
            .AddSingleton<IUnityShaderHlslAnnotator, UnityShaderHlslAnnotator>()
            .AddSingleton<IUnityBootstrapConfigLoader, UnityBootstrapConfigLoader>()
            .AddSingleton<IUnityProjectFixesService, UnityProjectFixesService>()
            .AddSingleton<IUnityCaseCollisionPlanner, UnityCaseCollisionPlanner>()
            .AddSingleton<IUnityPackageUnpacker, UnityPackageUnpacker>()
            .AddSingleton<IUnityPluginFetcher, UnityPluginFetcher>();
}
