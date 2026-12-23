# Sfm.Tools

Repository CLI for layered configuration, Windows game profiles, IL2CPP/Mono decompilation and class reconstruction verification/export, IL-verified polishing, Unity project repair, and Git LFS tar archives.

## Build and run

From WSL at the repository root:

```sh
dotnet build tools/dotnet/Sfm.Tools -c Release
./tools/sfm-tools.sh <command> [args...]
```

`./tools/sfm-tools.sh` runs the existing Release build (silently building it on first use if missing) and preserves the working directory.

- Structured command results are written to `stdout` (or to `--output` / `-o` where supported).
- Diagnostic logs go to `stderr`. Use `--log-level` / `-l` to change log verbosity (default: `Information`).

## Subtools

- [`config`](docs/config.md) — locate the repository root and query/dump layered YAML configuration (`game.yaml`, `config/`, `*.local.yaml`).
- [`profile`](docs/profile.md) — sync, launch, inspect, and stop layered Windows game profiles through WSL.
- [`reconstruct`](docs/reconstruct.md) — decompile assemblies at `game.langVersion`, build IL2CPP/Mono metadata indexes, triage assemblies, validate LLM-reconstructed C# candidates, retarget `.csproj` files, and export verified overrides to `extracted/reconstructed-cs/`.
- [`polish`](docs/polish.md) — inspect, IL-verify, batch-apply, migrate, and export declarative cross-class polish plans for `extracted/polished-cs/`.
- [`unity`](docs/unity.md) — bootstrap and upgrade standalone Unity projects, fetch pinned plugins, index assets (`unity-assets.sqlite`), rebind YAML GUIDs, extract/verify/migrate shaders, decode Addressables, and parse compile logs.
- [`lfs`](docs/lfs.md) — pack, unpack, and diff deterministic `.tar` archives declared in [`config/lfs.yaml`](../../../config/lfs.yaml).
- [`mods`](docs/mods.md) — pack stripped Mono/IL2CPP game reference `.nupkg` packages (with publicizing and polish-plan XML docs) and sync `mods/mixa3607--SfmMods/src/Build/Game.props`.

## Verification

```sh
./tools/check.sh dotnet jb
```

On pure Linux without WSL2 interop, pass `--no-wsl` to skip `Category=WslInterop` tests.
