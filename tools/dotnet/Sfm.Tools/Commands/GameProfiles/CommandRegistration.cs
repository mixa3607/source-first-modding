using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.GameProfiles;

public static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>();

        var command = parentCommand.AddCommand("profile", "SFM game profile commands");
        RegisterProfileCommand(command, services, "sync", "sync game profile files",
            (h, path, output) => h.SyncProfile(path, output));
        RegisterProfileCommand(command, services, "run", "run game profile (with sync)",
            (h, path, output) => h.RunProfile(path, output));
        RegisterProfileCommand(command, services, "stop", "stop game profile",
            (h, path, output) => h.StopProfile(path, output));
        RegisterProfileCommand(command, services, "status", "show game profile status",
            (h, path, output) => h.StatusProfile(path, output));
        RegisterCompileEval(command, services);
    }

    private static void RegisterCompileEval(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("compile-eval",
            "compile a C# snippet or script against the target game's runtime assemblies");
        var fileOpt = command.AddOption(new Option<string>("--file")
        {
            Description = "Path to the C# snippet or script file to compile",
            Required = true,
        });
        var repoRootOpt = command.AddRepoRootOption(
            "Repository root or nested path (defaults to searching upward from current directory)");
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.CompileEval(
                opts.GetRequiredValue(fileOpt),
                opts.GetValue(repoRootOpt)?.FullName,
                opts.GetRequiredValue(outputOpt)));
    }

    private static void RegisterProfileCommand(
        Command parentCommand,
        IServiceCollection services,
        string name,
        string description,
        Func<CommandHandlers, string, string, int> invoke)
    {
        var command = parentCommand.AddCommand(name, description);
        var profilePathArg = command.AddArgument(new Argument<string>("path")
        {
            Description = "Path to profile",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => invoke(
                handler,
                opts.GetRequiredValue(profilePathArg),
                opts.GetRequiredValue(outputOpt)));
    }
}
