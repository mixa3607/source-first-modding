using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Unity;

internal static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<UnityRebindService>()
            ;

        var command = parentCommand.AddCommand("unity", "Unity GUID rebinding and compiler log parsing commands");
        RegisterRebind(command, services);
        RegisterParseLog(command, services);
    }

    private static void RegisterRebind(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("rebind",
            "Rebind YAML asset GUID references in-place (precompiled DLL MonoScripts to .cs, dummy shaders/computes to real assets)");

        var projectOpt = command.AddOption(new Option<DirectoryInfo>("--project")
        {
            Required = true,
            Description = "Target Unity project root directory (containing Assets/)",
        });
        var dllMetaOpt = command.AddOption(new Option<string[]>("--dll-meta")
        {
            Description = "Path to a .dll.meta file whose DLL GUID should be rebound to .cs scripts (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var dllMetaDirOpt = command.AddOption(new Option<string[]>("--dll-meta-dir")
        {
            Description = "Directory scanned recursively for *.dll.meta files to rebind (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var excludeDllOpt = command.AddOption(new Option<string[]>("--exclude-dll")
        {
            Description = "DLL filename (with or without .dll) to exclude from --dll-meta-dir scanning (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var sourceDirOpt = command.AddOption(new Option<string[]>("--source-dir")
        {
            Description = "Directory indexed for target .cs/.shader/.compute assets and .meta GUIDs (repeatable; defaults to <project>/Assets and <project>/Library/PackageCache)",
            AllowMultipleArgumentsPerToken = false,
        });
        var unityDataOpt = command.AddOption(new Option<DirectoryInfo?>("--unity-data")
        {
            Description = "Optional Unity Editor/Data directory to also index BuiltInPackages",
        });
        var remapShadersOpt = command.AddOption(new Option<bool>("--remap-shaders")
        {
            Description = "Enable dummy shader GUID remapping by Shader \"Name\"",
        });
        var dummyShaderDirOpt = command.AddOption(new Option<string[]>("--dummy-shader-dir")
        {
            Description = "Directory containing dummy .shader + .shader.meta files to remap (repeatable; implies --remap-shaders)",
            AllowMultipleArgumentsPerToken = false,
        });
        var remapComputesOpt = command.AddOption(new Option<bool>("--remap-computes")
        {
            Description = "Enable dummy ComputeShader .asset GUID remapping to .compute by stem",
        });
        var dummyComputeDirOpt = command.AddOption(new Option<string[]>("--dummy-compute-dir")
        {
            Description = "Directory containing dummy ComputeShader .asset + .asset.meta files to remap (repeatable; implies --remap-computes)",
            AllowMultipleArgumentsPerToken = false,
        });
        var dryRunOpt = command.AddOption(new Option<bool>("--dry-run")
        {
            Description = "Report planned GUID rewrites without modifying any files on disk",
        });
        var failOnUnresolvedOpt = command.AddOption(new Option<bool>("--fail-on-unresolved")
        {
            Description = "Return exit code 1 if any targeted DLL script reference cannot be resolved",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Rebind(new UnityRebindOptions(
                ProjectDir: opts.GetRequiredValue(projectOpt).FullName,
                DllMetaPaths: opts.GetValue(dllMetaOpt) ?? [],
                DllMetaDirs: opts.GetValue(dllMetaDirOpt) ?? [],
                ExcludeDlls: opts.GetValue(excludeDllOpt) ?? [],
                SourceDirs: opts.GetValue(sourceDirOpt) ?? [],
                UnityDataDir: opts.GetValue(unityDataOpt)?.FullName,
                RemapShaders: opts.GetValue(remapShadersOpt),
                DummyShaderDirs: opts.GetValue(dummyShaderDirOpt) ?? [],
                RemapComputes: opts.GetValue(remapComputesOpt),
                DummyComputeDirs: opts.GetValue(dummyComputeDirOpt) ?? [],
                DryRun: opts.GetValue(dryRunOpt),
                FailOnUnresolved: opts.GetValue(failOnUnresolvedOpt))));
    }

    private static void RegisterParseLog(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("parse-log",
            "Summarize C# compiler errors and warnings from a Unity Editor log file");

        var logOpt = command.AddOption(new Option<FileInfo>("--log")
        {
            Required = true,
            Description = "Path to Unity Editor batch-compile log file",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ParseLog(opts.GetRequiredValue(logOpt)));
    }
}
