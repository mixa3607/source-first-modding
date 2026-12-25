# .NET conventions

## Accepted libraries

Use these libraries for the corresponding functionality in repository-owned
.NET code:

| Purpose | Library |
| --- | --- |
| Tests (only where a component needs them) | xUnit |
| Command-line argument parsing | System.CommandLine |
| Shell command calls | CliWrap |
| YAML parsing and serialization | YamlDotNet |
| JSON parsing and serialization | System.Text.Json |
| Diagnostic logging | Microsoft.Extensions.Logging |

Use the accepted library rather than an alternative package or a handwritten implementation. These choices do not apply to vendored code; when tests are warranted is defined in [`AGENTS.md`](../AGENTS.md#quality-and-tests).

## Logging

Use `ILogger` / `ILogger<T>` for diagnostic logs and configure logging providers
at the component's entry point. Keep command results, CLI help, and argument
errors separate from diagnostic logging.

## Dependencies

These conventions select libraries, not package versions. Use the framework-provided `System.Text.Json` when available rather than adding a redundant package reference.

## Static analysis

For `tools/dotnet/Sfm.slnx`, run build, tests, and ReSharper SWEA inspection via:

```sh
./tools/check.sh dotnet jb
# or inspect standalone after a Release build:
./tools/check.sh jb
```

For other repository `.NET` solutions (such as `mods/mixa3607--SfmMods/src/Sfm.Mods.slnx`), build in Release and run:

```sh
jb inspectcode --no-build --properties=Configuration=Release --severity=WARNING --format=Text --output=- <solution.slnx>
```

Resolve all reported warnings and errors before committing; avoid comment suppressions when a clean fix exists. Annotate reflection-serialized DTOs and externally invoked types with `[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]` from `JetBrains.Annotations` instead of disabling SWEA or using `// ReSharper disable`.

## Reuse and module size

Check `Sfm.Common` and `Sfm.Tools/Services/` before adding new helpers or parsers. File-size ceilings and copy-paste clone limits are enforced by `./tools/check.sh hygiene` against [`tools/hygiene-baseline.json`](../tools/hygiene-baseline.json) (capped files may only shrink).
