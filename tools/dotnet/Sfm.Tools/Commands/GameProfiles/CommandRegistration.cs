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
        RegisterStatus(command, services);
        RegisterLogs(command, services);
        RegisterScreenshot(command, services);
        RegisterExecCs(command, services);
    }

    private static void RegisterStatus(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("status", "show game profile and live runtime status");
        var profilePathArg = AddProfileArgument(command);
        var scenesOpt = command.AddOption(new Option<bool>("--scenes")
        {
            Description = "Include unloaded build scenes when live RuntimeControl status is available",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.StatusProfileAsync(
                opts.GetRequiredValue(profilePathArg),
                opts.GetValue(scenesOpt),
                opts.GetRequiredValue(outputOpt),
                ct));
    }

    private static void RegisterLogs(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("logs", "read buffered BepInEx and Unity logs from a running profile");
        var profilePathArg = AddProfileArgument(command);
        var limitOpt = command.AddOption(new Option<int>("--limit")
        {
            Description = "Maximum number of most recent matching entries (1..1000)",
            DefaultValueFactory = _ => 50,
        });
        var levelOpt = command.AddOption(new Option<string>("--level")
        {
            Description = "Severity filter: all, error, warning, info, debug",
            DefaultValueFactory = _ => "all",
        });
        var sinceIdOpt = command.AddOption(new Option<long?>("--since-id")
        {
            Description = "Return only log entries with id >= since-id",
        });
        var rawOpt = command.AddOption(new Option<bool>("--raw")
        {
            Description = "Emit plain log lines instead of JSON",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.LogsProfileAsync(
                opts.GetRequiredValue(profilePathArg),
                opts.GetValue(limitOpt),
                opts.GetRequiredValue(levelOpt),
                opts.GetValue(sinceIdOpt),
                opts.GetValue(rawOpt),
                opts.GetRequiredValue(outputOpt),
                ct));
    }

    private static void RegisterScreenshot(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("screenshot", "capture an in-game PNG screenshot from a running profile");
        var profilePathArg = AddProfileArgument(command);
        var superSizeOpt = command.AddOption(new Option<int>("--super-size")
        {
            Description = "Resolution multiplier (1..4)",
            DefaultValueFactory = _ => 1,
        });
        var outputOpt = command.AddOption(new Option<string?>("--output", "-o")
        {
            Description = "Destination PNG path (defaults to <runDir>/BepInEx/screenshots/screenshot-<timestamp>.png)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.ScreenshotProfileAsync(
                opts.GetRequiredValue(profilePathArg),
                opts.GetValue(superSizeOpt),
                opts.GetValue(outputOpt),
                ct));
    }

    private static void RegisterExecCs(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("exec-cs",
            "compile C# via Roslyn and execute it on Unity's main thread in a running profile");
        var profilePathArg = AddProfileArgument(command);
        var inputOpt = command.AddOption(new Option<string>("--input", "-i")
        {
            Description = "Input C# file path, or '-' to read from stdin",
            DefaultValueFactory = _ => "-",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.ExecCsProfileAsync(
                opts.GetRequiredValue(profilePathArg),
                opts.GetRequiredValue(inputOpt),
                opts.GetRequiredValue(outputOpt),
                ct));
    }

    private static void RegisterProfileCommand(
        Command parentCommand,
        IServiceCollection services,
        string name,
        string description,
        Func<CommandHandlers, string, string, int> invoke)
    {
        var command = parentCommand.AddCommand(name, description);
        var profilePathArg = AddProfileArgument(command);
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => invoke(
                handler,
                opts.GetRequiredValue(profilePathArg),
                opts.GetRequiredValue(outputOpt)));
    }

    private static Argument<string> AddProfileArgument(Command command) =>
        command.AddArgument(new Argument<string>("path")
        {
            Description = "Path to profile",
        });
}
