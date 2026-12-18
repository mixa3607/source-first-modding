using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;

namespace Sfm.Common.CommandLine;

public static class CliApplication
{
    public static Option<LogEventLevel> AddLogLevelOption(RootCommand rootCommand)
    {
        var logLevelOpt = new Option<LogEventLevel>("--log-level", "-l")
        {
            Description = "Logging level",
            DefaultValueFactory = _ => LogEventLevel.Information,
        };
        rootCommand.Add(logLevelOpt);
        return logLevelOpt;
    }

    public static IServiceCollection AddSfmCommonLogging(this IServiceCollection services, LogEventLevel level)
    {
        services.AddLogging(b =>
        {
            var logger = new LoggerConfiguration()
                .WriteTo.Console(standardErrorFromLevel: LogEventLevel.Verbose)
                .MinimumLevel.Is(level)
                .CreateLogger();
            b.AddSerilog(logger, dispose: true);
        });
        return services;
    }

    public static IServiceCollection AddSfmCommonServices(this IServiceCollection services) =>
        services
            .AddSingleton<ISerializationService, SerializationService>()
            .AddSingleton<ICommandFileManager, CommandFileManager>()
            .AddSingleton<IRepoManager, RepoManager>()
            .AddSingleton<IRepoConfigService, RepoConfigService>();

    public static Task<int> InvokeAsync(ParseResult parseResult) =>
        parseResult.InvokeAsync(new InvocationConfiguration
        {
            Error = Console.Error,
            Output = Console.Error,
        });
}
