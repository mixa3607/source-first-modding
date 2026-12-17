# Sfm.Tools

Repository CLI for layered configuration, Windows game profiles, IL2CPP/Mono class reconstruction verification and export, IL-verified polishing, C# syntax lowering, Unity project repair, and Git LFS tar archives.

## Build and run

From WSL at the repository root:

```sh
dotnet build tools/Sfm.Tools/Sfm.Tools -c Release
./tools/sfm-tools.sh <command> [args...]
```

`./tools/sfm-tools.sh` runs the existing Release build (silently building it on first use if missing) and preserves the working directory.

- Structured command results are written to `stdout` (or to `--output` / `-o` where supported).
- Diagnostic logs go to `stderr`. Use `--log-level` / `-l` to change log verbosity (default: `Information`).

## Subtools

- [`config`](docs/config.md) — locate the repository root and query/dump layered YAML configuration (`game.yaml`, `config/`, `*.local.yaml`).
- [`profile`](docs/profile.md) — sync, launch, inspect, and stop layered Windows game profiles through WSL.
- [`reconstruct`](docs/reconstruct.md) — validate LLM-reconstructed C# candidates and export verified overrides to `extracted/reconstructed-cs/`.
- [`polish`](docs/polish.md) — inspect, IL-verify, batch-apply, and export declarative cross-class polish plans for `extracted/polished-cs/`.
- [`lower`](docs/lower.md) — lower modern C# sources to a target Unity C# language version for `extracted/lowered-cs/`.
- [`unity`](docs/unity.md) — bootstrap standalone Unity projects, rebind Unity YAML GUID references in-place, extract shaders, decode Addressables, and parse Unity compile logs.
- [`lfs`](docs/lfs.md) — pack, unpack, and diff deterministic `.tar` archives declared in [`config/lfs.yaml`](../../config/lfs.yaml).

## Tests

Run the safety and invariant checks (from WSL2, includes `Category=WslInterop` tests):

```sh
dotnet run --project tools/Sfm.Tools/Sfm.Tools.Tests
```

On pure Linux without WSL2 interop (such as CI), exclude WSL interop tests:

```sh
dotnet run --project tools/Sfm.Tools/Sfm.Tools.Tests -- --filter-not-trait Category=WslInterop
```

## Shared primitives

New subcommands and passes should reuse the existing single-owner primitives rather than adding local copies:

- **Paths & symlinks:** `PathSafety` (`NormalizeRelativePath`, `ResolveWithin`, `TryGetRelativeUnixPath`, `EnsureNoSymlinks*`, `PathsOverlap`).
- **Files & encodings:** `FileOps` (`Utf8NoBom`/`Utf8Bom`, `WriteAtomic`, `WriteAllTextUtf8`, `PruneEmptyDirectories`, `EnumerateFilesDeterministic`).
- **Repo & config:** `IRepoManager.GetRepoRoot(startPath?)` and `ResolvedConfig.TryBind<T>`.
- **WSL / PowerShell:** `WslInterop` (`RunPowerShell*`, `ToWindowsPath*`, `EscapePowerShellSingleQuoted`).
- **Roslyn & AsmResolver:** `RoslynSymbolHelper`, `TypeNameHelper`, `SyntaxTriviaHelper`, `AsmResolverExtensions`, and `IReferenceModuleLoader.TryLoadType`/`LoadRequiredType`.
- **Unity YAML batch rewrites:** `IUnityProjectFiles` (`ResolveProjectDirs`, `ProcessYamlFiles`, `WriteYamlSafely` preserving BOM) and `UnityYamlDocument.RawBodyMayContain`.
- **CLI handlers & run exports:** `CommandExecution`, `CommandExtensions`, and `RunExportHelper`.
