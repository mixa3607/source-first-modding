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

        var repoOpt = command.AddOption(new Option<string?>("--repo")
        {
            Description = "Repository root (or subdirectory) containing game.yaml; defaults to current directory",
        });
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
        var noBepInExOpt = command.AddOption(new Option<bool>("--no-bepinex")
        {
            Description = "Exclude BepInEx core reference assemblies from the package",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.PackRefs(
                new PackRefsOptions(
                    RepoPath: opts.GetValue(repoOpt),
                    OutputDir: opts.GetValue(outputDirOpt),
                    Clean: opts.GetValue(cleanOpt),
                    Publicize: !opts.GetValue(noPublicizeOpt),
                    IncludeXmlDocs: !opts.GetValue(noXmlDocsOpt),
                    IncludeBepInEx: !opts.GetValue(noBepInExOpt)),
                opts.GetRequiredValue(outputOpt)));
    }

    private static void RegisterSync(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand(
            "sync",
            "pack game reference .nupkg into refs/ and regenerate src/Build/Game.props from game.yaml");

        var repoOpt = command.AddOption(new Option<string?>("--repo")
        {
            Description = "Repository root (or subdirectory) containing game.yaml; defaults to current directory",
        });
        var modDirOpt = command.AddOption(new Option<string?>("--mod-dir")
        {
            Description = "Mod solution root directory containing src/ (defaults to mods/mixa3607--SfmMods)",
        });
        var refsDirOpt = command.AddOption(new Option<string?>("--refs-dir")
        {
            Description = "Local NuGet feed directory for .nupkg output (defaults to <mod-dir>/refs)",
        });
        var noPackOpt = command.AddOption(new Option<bool>("--no-pack")
        {
            Description = "Skip packing and regenerate Game.props from an existing .nupkg or --package-version",
        });
        var pkgVersionOpt = command.AddOption(new Option<string?>("--package-version")
        {
            Description = "Explicit package version to write into Game.props (used with --no-pack)",
        });
        var noPublicizeOpt = command.AddOption(new Option<bool>("--no-publicize")
        {
            Description = "Do not publicize non-public game members on Mono",
        });
        var noXmlDocsOpt = command.AddOption(new Option<bool>("--no-xml-docs")
        {
            Description = "Do not include BepInEx XML docs or harvest comments from extracted/polished-cs/plans",
        });
        var noBepInExOpt = command.AddOption(new Option<bool>("--no-bepinex")
        {
            Description = "Exclude BepInEx core reference assemblies from the package",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Sync(
                new SyncModsOptions(
                    RepoPath: opts.GetValue(repoOpt),
                    ModDir: opts.GetValue(modDirOpt),
                    RefsDir: opts.GetValue(refsDirOpt),
                    Pack: !opts.GetValue(noPackOpt),
                    PackageVersion: opts.GetValue(pkgVersionOpt),
                    Publicize: !opts.GetValue(noPublicizeOpt),
                    IncludeXmlDocs: !opts.GetValue(noXmlDocsOpt),
                    IncludeBepInEx: !opts.GetValue(noBepInExOpt)),
                opts.GetRequiredValue(outputOpt)));
    }
}
