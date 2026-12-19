using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.AssetRipper.Services;
using Sfm.Common.CommandLine;

namespace Sfm.AssetRipper.Commands.Export;

internal static class CommandRegistration
{
    public static void Register(RootCommand rootCommand, IServiceCollection services)
    {
        services.AddSingleton<CommandHandlers>();

        var command = rootCommand.AddCommand("export", "Load Unity game files once and export requested views");
        var inputOpt = command.AddOption(new Option<string[]>("--input", "-i")
        {
            Description = "Input game directory or file path (repeatable)",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        });
        var unityProjectOpt = command.AddOption(new Option<string>("--unity-project")
        {
            Description = "Output directory for the reconstructed Unity project",
        });
        var primaryContentOpt = command.AddOption(new Option<string>("--primary-content")
        {
            Description = "Output directory for primary content assets",
        });
        var guidBaselineOpt = command.AddOption(new Option<string>("--guid-baseline")
        {
            Description = "Existing Unity project directory whose live .meta GUIDs should be preserved",
        });
        var decompileShadersOpt = command.AddOption(new Option<bool>("--decompile-shaders")
        {
            Description = "Decompile shaders via ShaderRipper instead of exporting DummyShader stubs",
        });
        var logFileOpt = command.AddOption(new Option<string>("--log-file")
        {
            Description = "Write AssetRipper diagnostic log to this file",
        });
        var overwriteOpt = command.AddOption(new Option<bool>("--overwrite")
        {
            Description = "Delete existing non-empty output directories before exporting",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services, (h, r) =>
            h.Export(
                new AssetRipperExportOptions(
                    Inputs: r.GetValue(inputOpt)!,
                    UnityProjectDir: r.GetValue(unityProjectOpt),
                    PrimaryContentDir: r.GetValue(primaryContentOpt),
                    GuidBaselineDir: r.GetValue(guidBaselineOpt),
                    DecompileShaders: r.GetValue(decompileShadersOpt),
                    LogFilePath: r.GetValue(logFileOpt),
                    Overwrite: r.GetValue(overwriteOpt)),
                r.GetValue(outputOpt)!));
    }
}
