using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Config;
using Sfm.Tools.Services.GameProfiles;
using Sfm.Tools.Services.Lfs;
using Sfm.Tools.Services.Lowering;
using Sfm.Tools.Services.Polish;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Roslyn;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Services.Unity;

namespace Sfm.Tools;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // init
        var services = new ServiceCollection();

        // reg commands
        var rootCommand = new RootCommand("SFM modding tools");
        var logLevelOpt = new Option<LogEventLevel>("--log-level", "-l")
        {
            Description = "Logging level",
            DefaultValueFactory = _ => LogEventLevel.Information,
        };
        rootCommand.Add(logLevelOpt);

        #pragma warning disable IDE0002
        Commands.Config.CommandRegistration.Register(rootCommand, services);
        Commands.GameProfiles.CommandRegistration.Register(rootCommand, services);
        Commands.Lfs.CommandRegistration.Register(rootCommand, services);
        Commands.Lower.CommandRegistration.Register(rootCommand, services);
        Commands.Polish.CommandRegistration.Register(rootCommand, services);
        Commands.Reconstruction.CommandRegistration.Register(rootCommand, services);
        Commands.Unity.CommandRegistration.Register(rootCommand, services);
        #pragma warning restore IDE0002

        // parse
        var parseResult = rootCommand.Parse(args);

        // reg services
        services.AddLogging(b =>
        {
            var logger = new LoggerConfiguration()
                .WriteTo.Console(standardErrorFromLevel: LogEventLevel.Verbose)
                .MinimumLevel.Is(parseResult.GetValue(logLevelOpt))
                .CreateLogger();
            b.AddSerilog(logger, dispose: true);
        });
        services
            .AddSingleton<ISerializationService, SerializationService>()
            .AddSingleton<ICommandFileManager, CommandFileManager>()
            .AddSingleton<IRepoManager, RepoManager>()
            .AddSingleton<IRepoConfigService, RepoConfigService>()
            .AddSingleton<IReferenceModuleLoader, ReferenceModuleLoader>()
            .AddSingleton<IProjectLoader, ProjectLoader>()
            .AddGameProfilesServices()
            .AddLfsServices()
            .AddLoweringServices()
            .AddPolishServices()
            .AddReconstructionServices()
            .AddUnityServices()
            ;

        // exec
        return await parseResult.InvokeAsync(new InvocationConfiguration()
        {
            Error = Console.Error, Output = Console.Error,
        });
    }
}
