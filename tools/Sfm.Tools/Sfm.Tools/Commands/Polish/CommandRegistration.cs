using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Polish;

internal static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<PolishService>()
            .AddSingleton<PolishRunExporter>()
            ;

        var command = parentCommand.AddCommand("polish", "IL-verified cross-class polish commands");
        RegisterScan(command, services);
        RegisterInspect(command, services);
        RegisterApply(command, services);
        RegisterApplyBatch(command, services);
        RegisterExport(command, services);
    }

    private static void RegisterScan(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("scan", "Scan a C# project for files and uninformative local/parameter names");

        var projectOpt = command.AddOption(new Option<FileInfo>("--project")
        {
            Required = true,
            Description = "Path to Assembly-CSharp.csproj",
        });
        var overridesOpt = command.AddOption(new Option<DirectoryInfo?>("--overrides")
        {
            Description = "Optional reconstructed overrides directory used to tag override files",
        });
        var topOpt = command.AddOption(new Option<int>("--top")
        {
            Description = "Maximum number of entries to return (0 returns all files)",
            DefaultValueFactory = _ => 50,
        });
        var renamePrivateOpt = command.AddOption(new Option<bool>("--rename-obfuscated-private-members")
        {
            Description = "Include obfuscated private fields and methods as renameable candidates",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Scan(
                opts.GetRequiredValue(projectOpt),
                opts.GetValue(overridesOpt),
                opts.GetValue(topOpt),
                opts.GetValue(renamePrivateOpt)));
    }

    private static void RegisterInspect(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("inspect",
            "Inspect a C# file's renameable symbols, comment targets, outgoing neighbors, and incoming references");

        var projectOpt = command.AddOption(new Option<FileInfo>("--project")
        {
            Required = true,
            Description = "Path to Assembly-CSharp.csproj",
        });
        var targetOpt = command.AddOption(new Option<FileInfo>("--target")
        {
            Required = true,
            Description = "Target C# file within the project",
        });
        var maxIncomingOpt = command.AddOption(new Option<int>("--max-incoming")
        {
            Description = "Maximum number of incoming referencing files to report",
            DefaultValueFactory = _ => 20,
        });
        var renamePrivateOpt = command.AddOption(new Option<bool>("--rename-obfuscated-private-members")
        {
            Description = "Include obfuscated private fields and methods as renameable candidates",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Inspect(
                opts.GetRequiredValue(projectOpt),
                opts.GetRequiredValue(targetOpt),
                opts.GetValue(maxIncomingOpt),
                opts.GetValue(renamePrivateOpt)));
    }

    private static void RegisterApply(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("apply",
            "Apply a declarative polish plan to one file and verify whole-assembly IL equivalence");

        var projectOpt = command.AddOption(new Option<FileInfo>("--project")
        {
            Required = true,
            Description = "Path to Assembly-CSharp.csproj",
        });
        var targetOpt = command.AddOption(new Option<FileInfo>("--target")
        {
            Required = true,
            Description = "Target C# file within the project",
        });
        var planOpt = command.AddOption(new Option<FileInfo>("--plan")
        {
            Required = true,
            Description = "Path to declarative polish plan JSON",
        });
        var outputOpt = command.AddOption(new Option<FileInfo?>("--output")
        {
            Description = "Optional destination path for the verified polished C# file",
        });
        var forbidNonPrivateOpt = command.AddOption(new Option<bool>("--forbid-non-private-params")
        {
            Description = "Disallow renaming parameters on non-private methods and indexers",
        });
        var renamePrivateOpt = command.AddOption(new Option<bool>("--rename-obfuscated-private-members")
        {
            Description = "Allow renaming obfuscated private fields and methods in single-file types",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Apply(
                opts.GetRequiredValue(projectOpt),
                opts.GetRequiredValue(targetOpt),
                opts.GetRequiredValue(planOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(forbidNonPrivateOpt),
                opts.GetValue(renamePrivateOpt)));
    }

    private static void RegisterApplyBatch(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("apply-batch",
            "Apply all polish plans in a directory and verify whole-assembly IL equivalence in one pass");

        var projectOpt = command.AddOption(new Option<FileInfo>("--project")
        {
            Required = true,
            Description = "Path to Assembly-CSharp.csproj",
        });
        var plansOpt = command.AddOption(new Option<DirectoryInfo>("--plans")
        {
            Required = true,
            Description = "Directory containing relative <path>.cs.json polish plans",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo?>("--output")
        {
            Description = "Optional output root for modified files (defaults to the project directory)",
        });
        var forbidNonPrivateOpt = command.AddOption(new Option<bool>("--forbid-non-private-params")
        {
            Description = "Disallow renaming parameters on non-private methods and indexers",
        });
        var renamePrivateOpt = command.AddOption(new Option<bool>("--rename-obfuscated-private-members")
        {
            Description = "Allow renaming obfuscated private fields and methods in single-file types",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ApplyBatch(
                opts.GetRequiredValue(projectOpt),
                opts.GetRequiredValue(plansOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(forbidNonPrivateOpt),
                opts.GetValue(renamePrivateOpt)));
    }

    private static void RegisterExport(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("export",
            "Export latest passed polish plans from class-polish runs into plans/ and manifest.json");

        var runsOpt = command.AddOption(new Option<DirectoryInfo?>("--runs")
        {
            Description = "Directory containing class-polish batch runs (defaults to tools/deno/class-polish/runs)",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo?>("--output")
        {
            Description = "Dataset directory receiving plans/ and manifest.json (defaults to extracted/polished-cs)",
        });
        var assemblyOpt = command.AddOption(new Option<string>("--assembly")
        {
            Description = "Target assembly name without .dll (defaults to Assembly-CSharp)",
            DefaultValueFactory = _ => "Assembly-CSharp",
        });
        var repoRootOpt = command.AddOption(new Option<DirectoryInfo?>("--repo-root")
        {
            Description = "Repository root (defaults to current working directory's enclosing repository)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Export(
                opts.GetValue(runsOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(repoRootOpt),
                opts.GetValue(assemblyOpt)!));
    }
}
