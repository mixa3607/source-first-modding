using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Lfs;

public static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<LfsArchiveService>()
            ;

        var command = parentCommand.AddCommand("lfs", "LFS archive pack, unpack, and diff commands");
        RegisterDiff(command, services);
        RegisterPack(command, services);
        RegisterUnpack(command, services);
    }

    private static void RegisterDiff(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("diff", "compare source directories with their LFS tar archives");
        var nameArg = AddNameArgument(command);
        var outputOpt = AddOutputOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Diff(
                opts.GetValue(nameArg),
                opts.GetRequiredValue(outputOpt)
            ));
    }

    private static void RegisterPack(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("pack", "pack source directories into deterministic LFS tar archives");
        var nameArg = AddNameArgument(command);
        var forceOpt = command.AddOption(new Option<bool>("--force", "-f")
        {
            Description = "Overwrite archive even if in sync or an unfetched LFS pointer",
        });
        var outputOpt = AddOutputOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Pack(
                opts.GetValue(nameArg),
                opts.GetValue(forceOpt),
                opts.GetRequiredValue(outputOpt)
            ));
    }

    private static void RegisterUnpack(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("unpack", "unpack LFS tar archives into their source directories");
        var nameArg = AddNameArgument(command);
        var cleanOpt = command.AddOption(new Option<bool>("--clean")
        {
            Description = "Remove extra files in source directory that are not in the archive",
        });
        var outputOpt = AddOutputOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Unpack(
                opts.GetValue(nameArg),
                opts.GetValue(cleanOpt),
                opts.GetRequiredValue(outputOpt)
            ));
    }

    private static Argument<string?> AddNameArgument(Command command) =>
        command.AddArgument(new Argument<string?>("name")
        {
            Description = "Archive name from config/lfs.yaml (omit to process all archives)",
            Arity = ArgumentArity.ZeroOrOne,
        });

    private static Option<string> AddOutputOption(Command command) =>
        command.AddOption(new Option<string>("--output", "-o")
        {
            Description = "Output file path, or '-' for stdout",
            DefaultValueFactory = _ => "-",
        });
}
