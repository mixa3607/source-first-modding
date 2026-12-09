using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Commands.GameProfiles.Handlers;
using Sfm.Tools.Commands.GameProfiles.Profile;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.GameProfiles;

public class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<ProfileLoader>()
            .AddSingleton<IEntryHandler, BepInExConfigHandler>()
            .AddSingleton<IEntryHandler, FileEntryHandler>()
            .AddSingleton<ProfileFiles>()
            .AddSingleton<FileMetadataReader>()
            .AddSingleton<GameProcess>()
            ;

        var command = parentCommand.AddCommand("profile", "SFM game profile commands");
        RegisterSync(command, services);
        RegisterRun(command, services);
        RegisterStop(command, services);
        RegisterStatus(command, services);
    }

    private static void RegisterSync(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("sync", "sync game profile files");
        var profilePathArg = AddProfilePathArgument(command);
        var outputOpt = AddOutputOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.SyncProfile(
                opts.GetRequiredValue(profilePathArg),
                opts.GetRequiredValue(outputOpt)
            ));
    }

    private static void RegisterRun(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("run", "run game profile (with sync)");
        var profilePathArg = AddProfilePathArgument(command);
        var outputOpt = AddOutputOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.RunProfile(
                opts.GetRequiredValue(profilePathArg),
                opts.GetRequiredValue(outputOpt)
            ));
    }

    private static void RegisterStop(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("stop", "stop game profile");
        var profilePathArg = AddProfilePathArgument(command);
        var outputOpt = AddOutputOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.StopProfile(
                opts.GetRequiredValue(profilePathArg),
                opts.GetRequiredValue(outputOpt)
            ));
    }

    private static void RegisterStatus(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("status", "show game profile status");
        var profilePathArg = AddProfilePathArgument(command);
        var outputOpt = AddOutputOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.StatusProfile(
                opts.GetRequiredValue(profilePathArg),
                opts.GetRequiredValue(outputOpt)
            ));
    }

    private static Argument<string> AddProfilePathArgument(Command command) =>
        command.AddArgument(new Argument<string>("path")
        {
            Description = "Path to profile",
        });

    private static Option<string> AddOutputOption(Command command) =>
        command.AddOption(new Option<string>("--output", "-o")
        {
            Description = "Output file path, or '-' for stdout",
            DefaultValueFactory = _ => "-",
        });
}
