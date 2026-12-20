using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Reconstruction;

internal static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<ReconstructConfigResolver>()
            .AddSingleton<ReconstructionExporter>()
            .AddSingleton<ReconstructionMigrator>()
            .AddSingleton<ReconstructionTriageService>();

        var command = parentCommand.AddCommand("reconstruct", "Class reconstruction commands (IL2CPP and Mono)");
        RegisterCheck(command, services);
        RegisterExport(command, services);
        RegisterMigrate(command, services);
        RegisterTriage(command, services);
        RegisterIl2CppIndex(command, services);
        RegisterMonoIndex(command, services);
        RegisterMonoIl(command, services);
        RegisterPeInspect(command, services);
        RegisterRetargetCsproj(command, services);
        RegisterDecompile(command, services);
    }

    private static void RegisterCheck(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("check", "Validate a reconstructed C# class");

        var candidateOpt = command.AddOption(new Option<FileInfo>("--file")
        {
            Required = true,
            Description = "Candidate C# file",
        });
        var fullTypeOpt = AddTypeOption(command, "Full type name");
        var assemblyOpt = command.AddAssemblyOption();
        var nativeFactsOpt = command.AddOption(new Option<FileInfo?>("--native-facts")
        {
            Description = "Native facts exported by mcp-reconstruct (required on il2cpp; unused on mono)",
        });
        var extraFactsOpt = command.AddOption(new Option<FileInfo?>("--extra-facts")
        {
            Description = "Optional 1-level callee and generic method native facts for second-pass verification (il2cpp)",
        });
        var backendOpt = command.AddOption(new Option<string?>("--backend")
        {
            Description = "Override scripting backend ('il2cpp' or 'mono'; defaults to game.scriptingBackend)",
        });
        var managedDirOpt = command.AddOption(new Option<DirectoryInfo?>("--managed-dir")
        {
            Description = "Override Mono Managed/ directory (defaults to datasets.managedDir)",
        });
        var langVersionOpt = command.AddOption(new Option<string?>("--lang-version")
        {
            Description = "Override C# language version (defaults to game.langVersion, or 9.0)",
        });
        var repoRootOpt = command.AddRepoRootOption("Repository root (defaults to the candidate's enclosing repository)");

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.CheckCandidate(
                opts.GetRequiredValue(candidateOpt),
                opts.GetRequiredValue(fullTypeOpt),
                opts.GetValue(nativeFactsOpt),
                opts.GetValue(extraFactsOpt),
                opts.GetValue(repoRootOpt),
                opts.GetRequiredValue(assemblyOpt),
                opts.GetValue(backendOpt),
                opts.GetValue(managedDirOpt),
                opts.GetValue(langVersionOpt)
            ));
    }

    private static void RegisterIl2CppIndex(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("il2cpp-index",
            "Build il2cpp.sqlite from Il2CppDumper outputs (DummyDll/, script.json, stringliteral.json)");

        var inputDirOpt = command.AddOption(new Option<DirectoryInfo>("--input-dir")
        {
            Required = true,
            Description = "Directory containing Il2CppDumper outputs (DummyDll/, script.json, optional stringliteral.json)",
        });
        var outputOpt = command.AddOption(new Option<FileInfo?>("--output")
        {
            Description = "Destination SQLite database path (defaults to <input-dir>/il2cpp.sqlite)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.BuildIl2CppIndex(
                opts.GetRequiredValue(inputDirOpt),
                opts.GetValue(outputOpt)
            ));
    }

    private static void RegisterMonoIndex(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("mono-index", "Build a SQLite metadata and string index from Mono Managed DLLs");

        var managedDirOpt = AddRequiredManagedDirOption(command);
        var outputOpt = command.AddOption(new Option<FileInfo>("--output")
        {
            Required = true,
            Description = "Destination SQLite database file",
        });
        var assemblyOpt = command.AddAssemblyOption("Primary target assembly name without .dll (indexed for string literals)");

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.BuildMonoIndex(
                opts.GetRequiredValue(managedDirOpt),
                opts.GetRequiredValue(outputOpt),
                opts.GetRequiredValue(assemblyOpt)
            ));
    }

    private static void RegisterMonoIl(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("mono-il", "Disassemble CIL methods from a Mono assembly with optional proxy resolution");

        var managedDirOpt = AddRequiredManagedDirOption(command);
        var fullTypeOpt = AddTypeOption(command, "Target type name");
        var targetsOpt = command.AddOption(new Option<string[]>("--target")
        {
            Required = true,
            Description = "Method name, Type.Method, or metadata token (0x06...) to disassemble",
            AllowMultipleArgumentsPerToken = false,
        });
        var assemblyOpt = command.AddAssemblyOption("Target assembly name without .dll");
        var rawOpt = command.AddOption(new Option<bool>("--raw")
        {
            Description = "Disable obfuscator proxy-call resolution annotations",
        });
        var offsetOpt = command.AddOption(new Option<int>("--instruction-offset")
        {
            DefaultValueFactory = _ => 0,
            Description = "Starting instruction index",
        });
        var limitOpt = command.AddOption(new Option<int>("--instruction-limit")
        {
            DefaultValueFactory = _ => 180,
            Description = "Maximum instructions to emit per method",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.InspectMonoIl(
                opts.GetRequiredValue(managedDirOpt),
                opts.GetRequiredValue(fullTypeOpt),
                opts.GetRequiredValue(targetsOpt),
                opts.GetValue(rawOpt),
                opts.GetValue(offsetOpt),
                opts.GetValue(limitOpt),
                opts.GetRequiredValue(assemblyOpt)
            ));
    }

    private static void RegisterPeInspect(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("pe-inspect",
            "Read PE image bounds and MSVC x64 FH3/FH4 catch funclets from GameAssembly.dll");

        var gameAssemblyOpt = command.AddOption(new Option<FileInfo>("--game-assembly")
        {
            Required = true,
            Description = "Path to GameAssembly.dll",
        });
        var funcletVaOpt = command.AddOption(new Option<string[]>("--funclet-va")
        {
            Description = "Virtual address (or RVA) to inspect for MSVC catch funclets (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.InspectPe(
                opts.GetRequiredValue(gameAssemblyOpt),
                opts.GetValue(funcletVaOpt) ?? []
            ));
    }

    private static void RegisterRetargetCsproj(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("retarget-csproj",
            "Retarget a decompiled .csproj to Library/net10.0 and rewrite non-BCL assembly references");

        var projectOpt = command.AddOption(new Option<FileInfo>("--project")
        {
            Required = true,
            Description = "Path to the .csproj file to update in place",
        });
        var refDirOpt = command.AddOption(new Option<DirectoryInfo>("--ref-dir")
        {
            Required = true,
            Description = "Directory containing non-BCL reference *.dll files (DummyDll/ or Managed/)",
        });
        var assemblyOpt = command.AddOption(new Option<string?>("--assembly")
        {
            Description = "Target assembly name to exclude from references (defaults to .csproj file stem)",
        });
        var hintBaseDirOpt = command.AddOption(new Option<DirectoryInfo?>("--hint-base-dir")
        {
            Description = "Base directory used to compute relative HintPath values (defaults to the .csproj directory)",
        });
        var cleanGeneratedOpt = command.AddOption(new Option<bool>("--clean-generated")
        {
            Description = "Remove Properties/ and compiler/Cpp2IL-generated boilerplate .cs files via Roslyn syntax inspection",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.RetargetCsproj(
                opts.GetRequiredValue(projectOpt),
                opts.GetRequiredValue(refDirOpt),
                opts.GetValue(assemblyOpt),
                opts.GetValue(hintBaseDirOpt),
                opts.GetValue(cleanGeneratedOpt)
            ));
    }

    private static void RegisterDecompile(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("decompile",
            "Decompile managed/Cpp2IL/interop assemblies to C# projects using embedded ICSharpCode.Decompiler");

        var inputDirOpt = command.AddOption(new Option<DirectoryInfo>("--input-dir")
        {
            Required = true,
            Description = "Directory containing *.dll assemblies to decompile",
        });
        var outputDirOpt = command.AddOption(new Option<DirectoryInfo>("--output-dir")
        {
            Required = true,
            Description = "Destination directory receiving one subdirectory per assembly",
        });
        var refDirOpt = command.AddOption(new Option<DirectoryInfo[]>("--reference-dir")
        {
            Description = "Assembly search directory for dependency resolution (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var langVersionOpt = command.AddOption(new Option<string?>("--lang-version")
        {
            Description = "Target C# language version for decompiled code and <LangVersion> (defaults to 9.0)",
        });
        var targetFrameworkOpt = command.AddOption(new Option<string?>("--target-framework")
        {
            Description = "Optional <TargetFramework> override written to generated .csproj files (for example 'net472')",
        });
        var forceLibraryOpt = command.AddOption(new Option<bool>("--force-library")
        {
            Description = "Force <OutputType>Library</OutputType> in generated .csproj files (needed for Cpp2IL outputs)",
        });
        var hintBaseDirOpt = command.AddOption(new Option<DirectoryInfo?>("--hint-base-dir")
        {
            Description = "Final output directory base used to compute relative <HintPath> entries when staging in a temp directory",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.DecompileAssemblies(
                opts.GetRequiredValue(inputDirOpt),
                opts.GetRequiredValue(outputDirOpt),
                opts.GetValue(refDirOpt) ?? [],
                opts.GetValue(langVersionOpt),
                opts.GetValue(targetFrameworkOpt),
                opts.GetValue(forceLibraryOpt),
                opts.GetValue(hintBaseDirOpt)
            ));
    }

    private static void RegisterExport(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("export",
            "Export latest verified reconstructed classes as stamped C# overrides");

        var runsOpt = command.AddOption(new Option<DirectoryInfo?>("--runs")
        {
            Description = "Directory containing class-reconstruct batch runs (defaults to tools/deno/class-reconstruct/runs)",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo?>("--output")
        {
            Description = "Dataset directory receiving overrides/<assembly>/ (defaults to extracted/reconstructed-cs)",
        });
        var assemblyOpt = command.AddAssemblyOption();
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ExportDataset(
                opts.GetValue(runsOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(repoRootOpt),
                opts.GetRequiredValue(assemblyOpt)
            ));
    }

    private static void RegisterMigrate(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("migrate",
            "Carry over unchanged reconstructed overrides across a game version update, 3-way merge Mono overrides, and stash stale overrides");

        var assemblyOpt = command.AddAssemblyOption();
        var allOpt = command.AddOption(new Option<bool>("--all")
        {
            Description = "Migrate overrides for all configured reconstruct.userAssemblies and overrides/* directories",
        });
        var prevOpt = command.AddOption(new Option<string?>("--prev")
        {
            Description = "Previous version suffix under extracted/.prev-<ver>/decompiled-cs/output/<backend>",
        });
        var prevDirOpt = command.AddOption(new Option<DirectoryInfo?>("--prev-dir")
        {
            Description = "Explicit path to previous decompiled root directory (<dir>/<assembly>/<assembly>.csproj)",
        });
        var datasetOpt = command.AddOption(new Option<DirectoryInfo?>("--dataset")
        {
            Description = "Reconstructed dataset directory (defaults to extracted/reconstructed-cs)",
        });
        var dryRunOpt = command.AddOption(new Option<bool>("--dry-run")
        {
            Description = "Report planned override migration actions without modifying files",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.MigrateOverridesAsync(
                opts.GetValue(repoRootOpt),
                opts.GetValue(datasetOpt),
                opts.GetValue(prevOpt),
                opts.GetValue(prevDirOpt),
                opts.GetRequiredValue(assemblyOpt),
                opts.GetValue(allOpt),
                opts.GetValue(dryRunOpt),
                ct));
    }

    private static void RegisterTriage(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("triage",
            "Prioritize classes for reconstruction by combining Roslyn compile errors, static artifacts, and Cpp2IL recovery-report.json");

        var assemblyOpt = command.AddAssemblyOption();
        var projectOpt = command.AddOption(new Option<FileInfo?>("--project")
        {
            Description = "Override decompiled .csproj path (defaults to datasets.decompiledRoot/<assembly>/<assembly>.csproj)",
        });
        var recoveryReportOpt = command.AddOption(new Option<FileInfo?>("--recovery-report")
        {
            Description = "Override Cpp2IL recovery-report.json path (auto-detected under datasets.cpp2ilOutput on il2cpp)",
        });
        var includeCleanOpt = command.AddOption(new Option<bool>("--include-clean")
        {
            Description = "Include Tier 3 clean types in the detailed types array",
        });
        var includeNonReconstructableOpt = command.AddOption(new Option<bool>("--include-non-reconstructable")
        {
            Description = "Include enums, interfaces, and zero-RVA POD types in the detailed types array",
        });
        var topOpt = command.AddOption(new Option<int?>("--top")
        {
            Description = "Limit the detailed types array to the highest-priority N entries",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.TriageAssembly(
                opts.GetRequiredValue(assemblyOpt),
                opts.GetValue(projectOpt),
                opts.GetValue(recoveryReportOpt),
                opts.GetValue(includeCleanOpt),
                opts.GetValue(includeNonReconstructableOpt),
                opts.GetValue(topOpt),
                opts.GetValue(repoRootOpt)
            ));
    }

    private static Option<DirectoryInfo> AddRequiredManagedDirOption(Command command) =>
        command.AddOption(new Option<DirectoryInfo>("--managed-dir")
        {
            Required = true,
            Description = "Directory containing Mono Managed/*.dll files",
        });

    private static Option<string> AddTypeOption(Command command, string description) =>
        command.AddOption(new Option<string>("--type")
        {
            Required = true,
            Description = description,
        });
}
