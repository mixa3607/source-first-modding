using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Commands.Reconstruction.Verification;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Reconstruction;

internal static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<CandidateVerifier>()
            .AddSingleton<ReconstructionExporter>()
            ;

        var command = parentCommand.AddCommand("reconstruct", "IL2CPP class reconstruction commands");
        RegisterCheck(command, services);
        RegisterExport(command, services);
    }

    private static void RegisterCheck(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("check", "Validate a reconstructed C# class");

        var candidateOpt = command.AddOption(new Option<FileInfo>("--file")
        {
            Required = true,
            Description = "Candidate C# file",
        });
        var fullTypeOpt = command.AddOption(new Option<string>("--type")
        {
            Required = true,
            Description = "Full IL2CPP type name",
        });
        var assemblyOpt = command.AddOption(new Option<string>("--assembly")
        {
            DefaultValueFactory = _ => "Assembly-CSharp",
            Description = "Target assembly name without .dll (defaults to Assembly-CSharp)",
        });
        var nativeFactsOpt = command.AddOption(new Option<FileInfo>("--native-facts")
        {
            Required = true,
            Description = "Native facts exported by mcp-reconstruct",
        });
        var extraFactsOpt = command.AddOption(new Option<FileInfo?>("--extra-facts")
        {
            Description = "Optional 1-level callee and generic method native facts for second-pass verification",
        });
        var repoRootOpt = command.AddOption(new Option<DirectoryInfo?>("--repo-root")
        {
            Description = "Repository root (defaults to the candidate's enclosing repository)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.CheckCandidate(
                opts.GetRequiredValue(candidateOpt),
                opts.GetRequiredValue(fullTypeOpt),
                opts.GetRequiredValue(nativeFactsOpt),
                opts.GetValue(extraFactsOpt),
                opts.GetValue(repoRootOpt),
                opts.GetValue(assemblyOpt) ?? "Assembly-CSharp"
            ));
    }

    private static void RegisterExport(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("export",
            "Export latest verified reconstructed classes as stamped C# overrides and manifest.json");

        var runsOpt = command.AddOption(new Option<DirectoryInfo?>("--runs")
        {
            Description = "Directory containing class-reconstruct batch runs (defaults to tools/deno/class-reconstruct/runs)",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo?>("--output")
        {
            Description = "Dataset directory receiving overrides/ and manifest.json (defaults to extracted/reconstructed-cs)",
        });
        var verifyOverrideOpt = command.AddOption(new Option<string[]>("--verify-override")
        {
            Description = "Include a non-passed run task (<FullType>=<RunId>) after live verification passes",
            AllowMultipleArgumentsPerToken = false,
        });
        var assemblyOpt = command.AddOption(new Option<string>("--assembly")
        {
            DefaultValueFactory = _ => "Assembly-CSharp",
            Description = "Target assembly name without .dll (defaults to Assembly-CSharp)",
        });
        var repoRootOpt = command.AddOption(new Option<DirectoryInfo?>("--repo-root")
        {
            Description = "Repository root (defaults to current working directory's enclosing repository)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ExportDataset(
                opts.GetValue(runsOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(verifyOverrideOpt) ?? [],
                opts.GetValue(repoRootOpt),
                opts.GetValue(assemblyOpt) ?? "Assembly-CSharp"
            ));
    }
}
