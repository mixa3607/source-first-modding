using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.AssetRipper.Pipeline.Modifiers.Upm;
using Sfm.Common.CommandLine;

namespace Sfm.AssetRipper.Commands.UpmCatalog;

internal static class CommandRegistration
{
    public static void Register(RootCommand rootCommand, IServiceCollection services)
    {
        services.AddSingleton<CommandHandlers>();

        var command = rootCommand.AddCommand(
            "build-upm-catalog",
            "Fetch pinned Unity UPM packages from packages.unity.com and rebuild upm-catalog.json.gz");

        var sourcesOpt = command.AddOption(new Option<string>("--sources")
        {
            Description = "Path to pinned UPM package sources manifest JSON",
            Required = true,
        });
        var catalogOutOpt = command.AddOption(new Option<string>("--catalog-output")
        {
            Description = "Destination path for the gzipped UPM catalog (default: upm-catalog.json.gz next to --sources)",
        });
        var cacheDirOpt = command.AddOption(new Option<string>("--cache-dir")
        {
            Description = "Directory to cache downloaded .tgz tarballs",
        });
        var refreshOpt = command.AddOption(new Option<bool>("--refresh")
        {
            Description = "Re-download tarballs even if already present in --cache-dir",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services, (h, r, ct) =>
        {
            var sourcesPath = r.GetValue(sourcesOpt)!;
            var catalogOutput = r.GetValue(catalogOutOpt);
            if (string.IsNullOrWhiteSpace(catalogOutput))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(sourcesPath))!;
                catalogOutput = Path.Combine(dir, "upm-catalog.json.gz");
            }

            return h.BuildAsync(
                new UpmCatalogBuildOptions(
                    SourcesPath: sourcesPath,
                    OutputPath: catalogOutput,
                    CacheDir: r.GetValue(cacheDirOpt),
                    Refresh: r.GetValue(refreshOpt)),
                r.GetValue(outputOpt)!,
                ct);
        });
    }
}
