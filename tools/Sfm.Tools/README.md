# Sfm.Tools

Repository CLI for game profiles, IL2CPP class reconstruction verification/export, and Git LFS tar archives.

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
- [`lower`](docs/lower.md) — lower C# 10–14 sources to C# 9.0 for `extracted/lowered-cs/`.
- [`unity`](docs/unity.md) — rebind Unity YAML GUID references in-place and parse Unity compile logs.
- [`lfs`](docs/lfs.md) — pack, unpack, and diff deterministic `.tar` archives declared in [`config/lfs.yaml`](../../config/lfs.yaml).

## Tests

Run the safety and invariant checks:

```sh
dotnet run --project tools/Sfm.Tools/Sfm.Tools.Tests
```
