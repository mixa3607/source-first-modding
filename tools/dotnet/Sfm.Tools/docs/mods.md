# `mods`

Pack stripped, compile-time-only game + BepInEx reference assemblies into a deterministic `.nupkg` and synchronize `src/Build/Game.props` from [`game.yaml`](../../../../game.yaml).

## Usage

```sh
./tools/sfm-tools.sh mods pack-refs [--repo <dir>] [--output-dir <dir>] [--clean] [--no-publicize] [--no-xml-docs] [--no-bepinex] [-o <path>]
./tools/sfm-tools.sh mods sync [--repo <dir>] [--mod-dir <dir>] [--refs-dir <dir>] [--no-pack] [--package-version <ver>] [--no-publicize] [--no-xml-docs] [--no-bepinex] [-o <path>]
```

Each subcommand writes a JSON report to `stdout` (or `--output` / `-o`) and diagnostic logs to `stderr`.

## Subcommands and invariants

- `pack-refs` reads `game.yaml`, selects `original/files/<dataDir>/Managed/*.dll` (excluding Mono BCL) on `mono` or `extracted/bepinex-libs/output/interop/*.dll` on `il2cpp`, adds mod-facing `extracted/bepinex-libs/output/core/*.dll` (unless `--no-bepinex`), strips IL bodies/resources/debug data (plus IL2CPP `Native*InfoPtr_*` fields and diagnostic attributes), adds `[assembly: ReferenceAssembly]`, and writes `ref/<tfm>/` entries into `Sfm.GameRefs.<Game>.<SemVer>-sfm.<sha8>.nupkg`.
  - **Mono publicizer (default on `mono`):** publicizes non-compiler-generated game types, fields (skipping event/member name collisions), and non-override methods, and injects `[assembly: IgnoresAccessChecksTo("...")]` (with a self-contained internal attribute) via `build/`.
  - **XML docs (default):** copies `core/*.xml` and harvests comments directly from committed `extracted/polished-cs/plans/<Assembly>/**/*.cs.json` (reverse-mapping renamed members and mapping IL2CPP fields to interop properties).
  - **Determinism & cache safety:** package version appends an 8-hex content hash (`-sfm.<sha8>`) so repacking after game updates, BepInEx upgrades, or new polish plans always invalidates `~/.nuget/packages` while identical inputs produce byte-identical `.nupkg` files.
  - `--clean` deletes only older `<PackageId>.*.nupkg` files inside the output directory.
- `sync` runs `pack-refs --clean` into `<mod-dir>/refs` (defaults to `mods/mixa3607--SfmMods/refs`) and rewrites `<mod-dir>/src/Build/Game.props` atomically from scratch with `ScriptingBackend`, `GameRefsPackageId`, and `GameRefsPackageVersion`. Pass `--no-pack` (optionally with `--package-version`) to regenerate `Game.props` without repacking.
