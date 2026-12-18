using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.AssetRipper.Pipeline;
using Sfm.AssetRipper.Pipeline.Modifiers.Upm;
using Sfm.AssetRipper.Services;
using Sfm.Common.CommandLine;

namespace Sfm.AssetRipper;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var services = new ServiceCollection();
        var rootCommand = new RootCommand("Headless AssetRipper CLI for Source-First Modding");
        var logLevelOpt = CliApplication.AddLogLevelOption(rootCommand);

        #pragma warning disable IDE0002
        Commands.Export.CommandRegistration.Register(rootCommand, services);
        Commands.UpmCatalog.CommandRegistration.Register(rootCommand, services);
        #pragma warning restore IDE0002

        var parseResult = rootCommand.Parse(args);

        services
            .AddSfmCommonLogging(parseResult.GetValue(logLevelOpt))
            .AddSfmCommonServices()
            .AddRipperPipelineModifiers()
            .AddSingleton<AssetRipperExportService>()
            .AddSingleton<UpmCatalogBuilder>();

        return await CliApplication.InvokeAsync(parseResult);
    }
}
