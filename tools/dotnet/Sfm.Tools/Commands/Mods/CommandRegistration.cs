using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;
using Sfm.Tools.Services.Mods;

namespace Sfm.Tools.Commands.Mods;

public static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services.AddTransient<CommandHandlers>();

        var command = parentCommand.AddCommand("mods", "Mod reference assembly packaging and project synchronization");
        RegisterPackRefs(command, services);
        RegisterSync(command, services);
    }

    private static void RegisterPackRefs(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand(
            "pack-refs",
            "pack stripped game and BepInEx reference assemblies into a deterministic .nupkg");

        var repoRootOpt = command.AddRepoRootOption();
        var outputDirOpt = command.AddOption(new Option<string?>("--output-dir")
        {
            Description = "Directory where the .nupkg is written (defaults to mods/mixa3607--SfmMods/refs)",
        });
        var cleanOpt = command.AddOption(new Option<bool>("--clean")
        {
            Description = "Remove older .nupkg files for the same package ID in the output directory",
        });
        var noPublicizeOpt = command.AddOption(new Option<bool>("--no-publicize")
        {
            Description = "Do not publicize non-public game members on Mono",
        });
        var noXmlDocsOpt = command.AddOption(new Option<bool>("--no-xml-docs")
        {
            Description = "Do not include BepInEx XML docs or harvest comments from extracted/polished-cs/plans",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.PackRefs(
                new PackRefsOptions(
                    RepoRoot: opts.GetValue(repoRootOpt)?.FullName,
                    OutputDir: opts.GetValue(outputDirOpt),
                    Clean: opts.GetValue(cleanOpt),
                    Publicize: !opts.GetValue(noPublicizeOpt),
                    IncludeXmlDocs: !opts.GetValue(noXmlDocsOpt)),
                opts.GetRequiredValue(outputOpt)));
    }

    private static void RegisterSync(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand(
            "sync",
            "pack game reference .nupkg into refs/ and regenerate src/Build/Game.props from game.yaml");

        var repoRootOpt = command.AddRepoRootOption();
        var modDirOpt = command.AddOption(new Option<string?>("--mod-dir")
        {
            Description = "Mod solution root directory containing src/ (defaults to mods/mixa3607--SfmMods)",
        });
        var noPublicizeOpt = command.AddOption(new Option<bool>("--no-publicize")
        {
            Description = "Do not publicize non-public game members on Mono",
        });
        var noXmlDocsOpt = command.AddOption(new Option<bool>("--no-xml-docs")
        {
            Description = "Do not include BepInEx XML docs or harvest comments from extracted/polished-cs/plans",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Sync(
                new SyncModsOptions(
                    RepoRoot: opts.GetValue(repoRootOpt)?.FullName,
                    ModDir: opts.GetValue(modDirOpt),
                    Publicize: !opts.GetValue(noPublicizeOpt),
                    IncludeXmlDocs: !opts.GetValue(noXmlDocsOpt)),
                opts.GetRequiredValue(outputOpt)));
    }
}
