# Unity Project Bootstrap CLI

Bootstraps a standalone Unity Editor project on Windows NTFS from
[`extracted/unity-assets/`](../../../extracted/unity-assets/README.md),
[`extracted/lowered-cs/`](../../../extracted/lowered-cs/README.md),
[`unity-project/template/`](../../../unity-project/README.md), and
[`vendor/unity-plugins/`](../../../vendor/unity-plugins/README.md), then resolves UPM packages, rebinds stub plugin and
shader GUIDs via [`Sfm.Tools unity rebind`](../../Sfm.Tools/docs/unity.md), and verifies clean Unity C# compilation.

## Prerequisites

- Deno 2.9 or newer and `rsync` on `PATH`.
- Materialized [`extracted/unity-assets/`](../../../extracted/unity-assets/README.md) (`datasets.exportedProjectDir` in
  [`game.yaml`](../../../game.yaml)).
- Materialized [`extracted/lowered-cs/`](../../../extracted/lowered-cs/README.md) (`datasets.loweredRoot` in
  [`game.yaml`](../../../game.yaml)).
- External binary Unity plugins fetched via [`vendor/unity-plugins/fetch.sh`](../../../vendor/unity-plugins/README.md)
  when `unityProjectBootstrap.externalPlugins` is configured.
- A Release build of [`Sfm.Tools`](../../Sfm.Tools/README.md).
- Matching Unity Editor (`game.unityVersion`) installed on Windows, with target NTFS directory (`unityProject.localDir`)
  and Unity executable (`unityProject.unityExe`, or `UNITY_EXE` env) configured in gitignored `game.local.yaml`.

## Run

Run all four phases end-to-end (`prepare` -> `resolve-packages` -> `rebind` -> `verify-compile`):

```sh
cd tools/deno/unity-project-bootstrap
deno task run
```

Run a single phase or dry-run:

```sh
cd tools/deno/unity-project-bootstrap
deno task run --set unityProjectBootstrap.phase=prepare --set unityProjectBootstrap.dryRun=true
```

Uses the standard `--tool unity-project-bootstrap` config layers ([`config.md`](../../Sfm.Tools/docs/config.md),
[`deno-conventions.md`](../../../docs/deno-conventions.md)), with defaults in [`appsettings.yaml`](appsettings.yaml) and
annotated per-game item schemas (`packages`, `localAssemblies`, `externalPlugins`, `rebindPlugins`, `removePlugins`,
`unpackPackageResources`) in [`config/unity-project-bootstrap.yaml`](../../../config/unity-project-bootstrap.yaml).

Exit codes: `0` on success, `1` when final Unity compilation reports errors, `2` on invalid configuration or failed
bootstrap phase.

## Phases and invariants

- **`prepare`**: incrementally syncs `ExportedProject/{Assets,Packages,ProjectSettings}` and `unity-project/template`
  into `targetDir` (never touching `.git`), automatically disambiguates ext4-to-NTFS case-only filename collisions as
  `*__case<N>.<ext>` preserving `.meta` GUIDs (reporting `inResources: true` collisions in the JSON summary), applies
  AssetRipper project/meta compatibility fixes, overlays `primaryAssembly` (skipped when `null`) and `localAssemblies`
  (preserving `.meta` GUIDs and rebinding/removing stub DLLs), replaces `externalPlugins`, merges `packages` into
  `Packages/manifest.json`, and deletes `removePlugins`.
- **`resolve-packages`**: runs `Tools/unity.sh compile` once (passing `UNITY_EXE` from `unityProject.unityExe`) to
  populate `Library/PackageCache` and fails fast on Unity Package Manager resolution errors.
- **`rebind`**: unpacks `unpackPackageResources` (rejecting path traversal), runs `Sfm.Tools unity rebind` across
  `rebindPlugins` (plus `BuiltInPackages`, optional dummy shader/compute remapping, and optional
  `--dedup-dummy-shaders`), deletes rebound stub DLLs + `.meta`, and optionally runs
  `Sfm.Tools unity fix-serialize-refs` (`fixSerializeRefV1`).
- **`verify-compile`**: runs `Tools/unity.sh compile` and summarizes `Logs/batch-compile.log` via
  `Sfm.Tools unity parse-log`.

> [!NOTE]
> Bootstrap passes `UNITY_EXE` only to its own `Tools/unity.sh` invocations and does not write `Tools/.env` in
> `targetDir`. Create `<targetDir>/Tools/.env` from `Tools/.env.example` before running `./Tools/unity.sh` directly.

## Verification

```sh
cd tools/deno/unity-project-bootstrap
deno task check
deno task test
```
