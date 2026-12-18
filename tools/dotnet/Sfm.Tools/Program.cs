using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;
using Sfm.Tools.Services.GameProfiles;
using Sfm.Tools.Services.Lfs;
using Sfm.Tools.Services.Lowering;
using Sfm.Tools.Services.Polish;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Roslyn;
using Sfm.Tools.Services.Unity;

namespace Sfm.Tools;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var services = new ServiceCollection();
        var rootCommand = new RootCommand("SFM modding tools");
        var logLevelOpt = CliApplication.AddLogLevelOption(rootCommand);

        #pragma warning disable IDE0002
        Commands.Config.CommandRegistration.Register(rootCommand, services);
        Commands.GameProfiles.CommandRegistration.Register(rootCommand, services);
        Commands.Lfs.CommandRegistration.Register(rootCommand, services);
        Commands.Lower.CommandRegistration.Register(rootCommand, services);
        Commands.Polish.CommandRegistration.Register(rootCommand, services);
        Commands.Reconstruction.CommandRegistration.Register(rootCommand, services);
        Commands.Unity.CommandRegistration.Register(rootCommand, services);
        #pragma warning restore IDE0002

        var parseResult = rootCommand.Parse(args);

        services
            .AddSfmCommonLogging(parseResult.GetValue(logLevelOpt))
            .AddSfmCommonServices()
            .AddSingleton<IReferenceModuleLoader, ReferenceModuleLoader>()
            .AddSingleton<IProjectLoader, ProjectLoader>()
            .AddGameProfilesServices()
            .AddLfsServices()
            .AddLoweringServices()
            .AddPolishServices()
            .AddReconstructionServices()
            .AddUnityServices();

        return await CliApplication.InvokeAsync(parseResult);
    }
}
