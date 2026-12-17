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

Use the accepted library rather than an alternative package or a handwritten
implementation of the same functionality. Components do not need dependencies
for functionality they do not use. These choices do not apply to vendored code.
This table selects libraries; it does not require a test suite — when tests are
warranted is defined in [`AGENTS.md`](../AGENTS.md#tests).

## Logging

Use `ILogger` / `ILogger<T>` for diagnostic logs and configure logging providers
at the component's entry point. Keep command results, CLI help, and argument
errors separate from diagnostic logging.

## Dependencies

These conventions select libraries, not package versions.

Use the framework-provided `System.Text.Json` when available; do not add a
redundant package reference.

Recording these conventions does not itself migrate existing implementations.

## Static analysis

After completing changes in a repository-owned .NET solution, build it and run
ReSharper inspection with solution-wide analysis filtered to warnings and errors:

```sh
jb inspectcode --no-build --severity=WARNING --format=Text --output=- <solution.slnx>
```

Resolve all reported warnings and errors before committing; avoid comment
suppressions when a clean fix exists. Annotate reflection-serialized DTOs and
externally invoked types with `[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]`
from `JetBrains.Annotations` instead of disabling SWEA or using `// ReSharper disable`.
