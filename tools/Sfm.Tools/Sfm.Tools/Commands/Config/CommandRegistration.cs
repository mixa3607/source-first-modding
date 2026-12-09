using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Config;

public enum ConfigOutputFormat
{
    Raw,
    Json,
    Yaml,
}

public static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services.AddTransient<CommandHandlers>();

        var command = parentCommand.AddCommand("config", "Repository layered YAML configuration commands");
        RegisterRoot(command, services);
        RegisterGet(command, services);
        RegisterDump(command, services);
    }

    private static void RegisterRoot(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("root", "Print the repository root directory containing game.yaml");
        var fromOpt = command.AddOption(new Option<string?>("--from")
        {
            Description = "Starting directory for upward game.yaml search (defaults to current working directory)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Root(opts.GetValue(fromOpt)));
    }

    private static void RegisterGet(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("get", "Read a single value or subtree from the layered configuration");
        var selectorArg = command.AddArgument(new Argument<string>("selector")
        {
            Description = "Dot/index path selector (e.g. game.exeName, assemblies.extra[0], packages[\"com.unity.ugui\"])",
        });
        var toolOpt = AddToolOption(command);
        var defaultsOpt = AddDefaultsOption(command);
        var noLocalOpt = AddNoLocalOption(command);
        var formatOpt = command.AddOption(new Option<ConfigOutputFormat>("--format", "-f")
        {
            Description = "Output format: raw, json, or yaml (defaults to raw)",
            DefaultValueFactory = _ => ConfigOutputFormat.Raw,
        });
        var defaultOpt = command.AddOption(new Option<string?>("--default")
        {
            Description = "Fallback string value when the selector is missing or null",
        });
        var explainOpt = command.AddOption(new Option<bool>("--explain")
        {
            Description = "Show per-layer resolution trace for the selector",
        });
        var repoRootOpt = AddRepoRootOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Get(
                opts.GetRequiredValue(selectorArg),
                opts.GetValue(toolOpt),
                opts.GetValue(defaultsOpt),
                opts.GetValue(noLocalOpt),
                opts.GetValue(formatOpt),
                opts.GetValue(defaultOpt),
                opts.GetValue(explainOpt),
                opts.GetValue(repoRootOpt)));
    }

    private static void RegisterDump(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("dump", "Print the full merged layered configuration");
        var toolOpt = AddToolOption(command);
        var defaultsOpt = AddDefaultsOption(command);
        var noLocalOpt = AddNoLocalOption(command);
        var formatOpt = command.AddOption(new Option<ConfigOutputFormat>("--format", "-f")
        {
            Description = "Output format: yaml or json (defaults to yaml)",
            DefaultValueFactory = _ => ConfigOutputFormat.Yaml,
        });
        var explainOpt = command.AddOption(new Option<bool>("--explain")
        {
            Description = "Include layer load statuses alongside the merged configuration",
        });
        var repoRootOpt = AddRepoRootOption(command);

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Dump(
                opts.GetValue(toolOpt),
                opts.GetValue(defaultsOpt),
                opts.GetValue(noLocalOpt),
                opts.GetValue(formatOpt),
                opts.GetValue(explainOpt),
                opts.GetValue(repoRootOpt)));
    }

    private static Option<string?> AddToolOption(Command command) =>
        command.AddOption(new Option<string?>("--tool", "-t")
        {
            Description = "Tool slug for tools/deno/<tool>/appsettings.yaml and config/<tool>[.local].yaml",
        });

    private static Option<string?> AddDefaultsOption(Command command) =>
        command.AddOption(new Option<string?>("--defaults")
        {
            Description = "Explicit base defaults YAML file (replaces tools/deno/<tool>/appsettings.yaml)",
        });

    private static Option<bool> AddNoLocalOption(Command command) =>
        command.AddOption(new Option<bool>("--no-local")
        {
            Description = "Skip game.local.yaml and config/<tool>.local.yaml",
        });

    private static Option<string?> AddRepoRootOption(Command command) =>
        command.AddOption(new Option<string?>("--repo-root")
        {
            Description = "Repository root or nested path (defaults to searching upward from current directory)",
        });
}
