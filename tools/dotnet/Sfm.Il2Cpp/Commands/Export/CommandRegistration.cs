using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;
using Sfm.Il2Cpp.Services;

namespace Sfm.Il2Cpp.Commands.Export;

internal static class CommandRegistration
{
    public static void Register(RootCommand rootCommand, IServiceCollection services)
    {
        services.AddSingleton<CommandHandlers>();

        var command = rootCommand.AddCommand("export",
            "Export kuna-metadata.json, types.h, and il2cpp.sqlite directly from GameAssembly.dll and global-metadata.dat");

        var gameAssemblyOpt = command.AddOption(new Option<FileInfo>("--game-assembly", "-g")
        {
            Description = "Path to GameAssembly.dll",
            Required = true,
        });
        var metadataOpt = command.AddOption(new Option<FileInfo>("--metadata", "-m")
        {
            Description = "Path to global-metadata.dat",
            Required = true,
        });
        var outDirOpt = command.AddOption(new Option<DirectoryInfo>("--output-dir")
        {
            Description = "Output directory for kuna-metadata.json, types.h, and il2cpp.sqlite",
            Required = true,
        });
        var unityVersionOpt = command.AddOption(new Option<string?>("--unity-version", "-u")
        {
            Description = "Explicit Unity version (auto-detected from game data files when omitted)",
        });
        var noSqliteOpt = command.AddOption(new Option<bool>("--no-sqlite")
        {
            Description = "Skip il2cpp.sqlite generation (emit kuna-metadata.json and types.h only)",
        });
        var outputOpt = command.AddOutputOption();

        command.SetAction<CommandHandlers>(services, (h, r) =>
            h.Export(
                new Il2CppExportOptions(
                    GameAssemblyPath: r.GetRequiredValue(gameAssemblyOpt).FullName,
                    MetadataPath: r.GetRequiredValue(metadataOpt).FullName,
                    OutDir: r.GetRequiredValue(outDirOpt).FullName,
                    UnityVersion: r.GetValue(unityVersionOpt),
                    EmitSqlite: !r.GetValue(noSqliteOpt)),
                r.GetValue(outputOpt)!));
    }
}
