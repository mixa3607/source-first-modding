using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;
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
            .AddSingleton<PolishMigrator>()
            ;

        var command = parentCommand.AddCommand("polish", "IL-verified cross-class polish commands");
        RegisterScan(command, services);
        RegisterInspect(command, services);
        RegisterApply(command, services);
        RegisterApplyBatch(command, services);
        RegisterExport(command, services);
        RegisterMigrate(command, services);
    }

    private static void RegisterScan(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("scan", "Scan a C# project for files and uninformative local/parameter names");

        var projectOpt = AddProjectOption(command);
        var overridesOpt = command.AddOption(new Option<DirectoryInfo?>("--overrides")
        {
            Description = "Optional reconstructed overrides directory used to tag override files",
        });
        var topOpt = command.AddOption(new Option<int>("--top")
        {
            Description = "Maximum number of entries to return (0 returns all files)",
            DefaultValueFactory = _ => 50,
        });
        var renamePrivateOpt = AddRenamePrivateMembersOption(
            command, "Include obfuscated private fields and methods as renameable candidates");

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

        var projectOpt = AddProjectOption(command);
        var targetOpt = AddTargetOption(command);
        var maxIncomingOpt = command.AddOption(new Option<int>("--max-incoming")
        {
            Description = "Maximum number of incoming referencing files to report",
            DefaultValueFactory = _ => 20,
        });
        var renamePrivateOpt = AddRenamePrivateMembersOption(
            command, "Include obfuscated private fields and methods as renameable candidates");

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

        var projectOpt = AddProjectOption(command);
        var targetOpt = AddTargetOption(command);
        var planOpt = command.AddOption(new Option<FileInfo>("--plan")
        {
            Required = true,
            Description = "Path to declarative polish plan JSON",
        });
        var outputOpt = command.AddOption(new Option<FileInfo?>("--output")
        {
            Description = "Optional destination path for the verified polished C# file",
        });
        var renamePrivateOpt = AddRenamePrivateMembersOption(
            command, "Allow renaming obfuscated private fields and methods in single-file types");

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Apply(
                opts.GetRequiredValue(projectOpt),
                opts.GetRequiredValue(targetOpt),
                opts.GetRequiredValue(planOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(renamePrivateOpt)));
    }

    private static void RegisterApplyBatch(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("apply-batch",
            "Apply all polish plans in a directory and verify whole-assembly IL equivalence in one pass");

        var projectOpt = AddProjectOption(command);
        var plansOpt = command.AddOption(new Option<DirectoryInfo>("--plans")
        {
            Required = true,
            Description = "Directory containing relative <path>.cs.json polish plans",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo?>("--output")
        {
            Description = "Optional output root for modified files (defaults to the project directory)",
        });
        var renamePrivateOpt = AddRenamePrivateMembersOption(
            command, "Allow renaming obfuscated private fields and methods in single-file types");

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ApplyBatch(
                opts.GetRequiredValue(projectOpt),
                opts.GetRequiredValue(plansOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(renamePrivateOpt)));
    }

    private static void RegisterExport(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("export",
            "Export latest passed polish plans from class-polish runs into plans/<assembly>/");

        var runsOpt = command.AddOption(new Option<DirectoryInfo?>("--runs")
        {
            Description = "Directory containing class-polish batch runs (defaults to tools/deno/class-polish/runs)",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo?>("--output")
        {
            Description = "Dataset directory receiving plans/<assembly>/ (defaults to extracted/polished-cs)",
        });
        var assemblyOpt = command.AddAssemblyOption();
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Export(
                opts.GetValue(runsOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(repoRootOpt),
                opts.GetRequiredValue(assemblyOpt)));
    }

    private static void RegisterMigrate(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("migrate",
            "Validate committed polish plans against materialized reconstructed assemblies and stash stale plans");

        var assemblyOpt = command.AddAssemblyOption();
        var allOpt = command.AddOption(new Option<bool>("--all")
        {
            Description = "Migrate polish plans for all assembly directories under plans/",
        });
        var datasetOpt = command.AddOption(new Option<DirectoryInfo?>("--dataset")
        {
            Description = "Polished dataset directory (defaults to extracted/polished-cs)",
        });
        var reconstructedRootOpt = command.AddOption(new Option<DirectoryInfo?>("--reconstructed-root")
        {
            Description = "Materialized reconstructed assemblies root (defaults to datasets.reconstructedRoot)",
        });
        var renamePrivateOpt = AddRenamePrivateMembersOption(
            command, "Allow renaming obfuscated private fields and methods in single-file types");
        var dryRunOpt = command.AddOption(new Option<bool>("--dry-run")
        {
            Description = "Report planned migration actions without moving files",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Migrate(
                opts.GetValue(repoRootOpt),
                opts.GetValue(datasetOpt),
                opts.GetValue(reconstructedRootOpt),
                opts.GetRequiredValue(assemblyOpt),
                opts.GetValue(allOpt),
                opts.GetValue(renamePrivateOpt),
                opts.GetValue(dryRunOpt)));
    }

    private static Option<FileInfo> AddProjectOption(Command command) =>
        command.AddOption(new Option<FileInfo>("--project")
        {
            Required = true,
            Description = "Path to Assembly-CSharp.csproj",
        });

    private static Option<FileInfo> AddTargetOption(Command command) =>
        command.AddOption(new Option<FileInfo>("--target")
        {
            Required = true,
            Description = "Target C# file within the project",
        });

    private static Option<bool> AddRenamePrivateMembersOption(Command command, string description) =>
        command.AddOption(new Option<bool>("--rename-obfuscated-private-members")
        {
            Description = description,
        });
}
