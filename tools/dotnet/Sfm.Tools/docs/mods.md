# `mods`

Pack stripped, compile-time-only game and BepInEx reference assemblies into a deterministic `.nupkg`, and synchronize `src/Build/Game.props` from [`game.yaml`](../../../../game.yaml).

## Usage

```sh
./tools/sfm-tools.sh mods pack-refs [--repo-root <dir>] [--output-dir <dir>] [--clean] [--no-publicize] [--no-xml-docs] [-o <path>]
./tools/sfm-tools.sh mods sync [--repo-root <dir>] [--mod-dir <dir>] [--no-publicize] [--no-xml-docs] [-o <path>]
```

Each subcommand writes a JSON report to `stdout` (or `--output` / `-o`) and diagnostic logs to `stderr`.

## Subcommands and invariants

- `pack-refs` requires `game.scriptingBackend` (`mono` or `il2cpp`) in `game.yaml`, `datasets.managedDir` on `mono`, and `extracted/bepinex-libs/output/core` (plus `output/interop` on `il2cpp`). It emits a compile-time-only `.nupkg` whose version embeds a deterministic content hash so repacking after baseline bumps, BepInEx updates, or polish plan changes always invalidates `~/.nuget/packages` while identical inputs produce byte-identical archives.
  - On `mono`, game assemblies are publicized by default and paired with runtime access-check exemptions (disable with `--no-publicize`).
  - XML documentation is bundled by default from BepInEx core `.xml` files and committed `extracted/polished-cs/plans/` (disable with `--no-xml-docs`).
  - `--clean` removes only older `.nupkg` files for the same package ID inside the output directory.
- `sync` runs `pack-refs --clean` into `<mod-dir>/refs` (default: `mods/mixa3607--SfmMods/refs`) and atomically regenerates `<mod-dir>/src/Build/Game.props` from scratch.
