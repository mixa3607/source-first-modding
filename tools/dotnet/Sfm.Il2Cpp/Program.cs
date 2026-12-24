using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;
using Sfm.Il2Cpp.Services;

namespace Sfm.Il2Cpp;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var services = new ServiceCollection();
        var rootCommand = new RootCommand("Headless LibCpp2IL metadata exporter for Source-First Modding");
        var logLevelOpt = CliApplication.AddLogLevelOption(rootCommand);

        #pragma warning disable IDE0002
        Commands.Export.CommandRegistration.Register(rootCommand, services);
        #pragma warning restore IDE0002

        var parseResult = rootCommand.Parse(args);

        services
            .AddSfmCommonLogging(parseResult.GetValue(logLevelOpt))
            .AddSfmCommonServices()
            .AddSingleton<Il2CppExportService>();

        return await CliApplication.InvokeAsync(parseResult);
    }
}
