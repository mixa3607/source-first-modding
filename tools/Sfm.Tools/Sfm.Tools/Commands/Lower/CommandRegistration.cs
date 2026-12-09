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
            .AddSingleton<CSharp9LowerService>()
            ;

        var command = parentCommand.AddCommand(
            "lower",
            "Lower C# 10-14 syntax (file-scoped namespaces, primary constructors, C# 14 field auto-properties) to C# 9.0");

        var inputOpt = command.AddOption(new Option<DirectoryInfo>("--input")
        {
            Required = true,
            Description = "Input directory containing C# source files",
        });
        var outputOpt = command.AddOption(new Option<DirectoryInfo>("--output")
        {
            Required = true,
            Description = "Output directory receiving lowered C# 9.0 source files",
        });
        var dummyDllDirOpt = command.AddOption(new Option<DirectoryInfo?>("--dummy-dll-dir")
        {
            Description = "Optional DummyDll directory for whole-assembly semantic compile check under C# 9.0",
        });
        var assemblyNameOpt = command.AddOption(new Option<string?>("--assembly-name")
        {
            Description = "Target assembly name without .dll (skipped from DummyDll references; defaults to Assembly-CSharp)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Lower(
                opts.GetRequiredValue(inputOpt),
                opts.GetRequiredValue(outputOpt),
                opts.GetValue(dummyDllDirOpt),
                opts.GetValue(assemblyNameOpt)));
    }
}
