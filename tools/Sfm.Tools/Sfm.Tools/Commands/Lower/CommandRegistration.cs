using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Utils.CommandLine;

namespace Sfm.Tools.Commands.Lower;

internal static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<CSharpLowerService>()
            ;

        var command = parentCommand.AddCommand(
            "lower",
            "Lower modern C# syntax to a target C# language version");

        var inputOpt = command.AddOption(new Option<DirectoryInfo>("--input")
        {
            Required = true,
            Description = "Input directory containing C# source files",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo>("--output")
        {
            Required = true,
            Description = "Output directory receiving lowered C# source files",
        });
        var langVersionOpt = command.AddOption(new Option<string>("--lang-version")
        {
            Required = true,
            Description = "Target C# language version (for example '8.0' or '9.0')",
        });
        var dummyDllDirOpt = command.AddOption(new Option<DirectoryInfo?>("--dummy-dll-dir")
        {
            Description = "Optional DummyDll directory for whole-assembly semantic compile check under the target C# version",
        });
        var assemblyNameOpt = command.AddOption(new Option<string?>("--assembly-name")
        {
            Description = "Target assembly name without .dll (skipped from DummyDll references; defaults to Assembly-CSharp)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Lower(
                opts.GetRequiredValue(inputOpt),
                opts.GetRequiredValue(outputOpt),
                opts.GetRequiredValue(langVersionOpt),
                opts.GetValue(dummyDllDirOpt),
                opts.GetValue(assemblyNameOpt)));
    }
}
