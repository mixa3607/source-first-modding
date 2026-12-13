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
- Matching Unity Editor (`game.unityVersion`) installed on Windows, and target NTFS directory set under
  `unityProject.localDir` in gitignored `game.local.yaml`.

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

Configuration is loaded via `Sfm.Tools config dump --tool unity-project-bootstrap --format json` (merging
[`appsettings.yaml`](appsettings.yaml), [`game.yaml`](../../../game.yaml), `config/unity-project-bootstrap.yaml`,
`game.local.yaml`, and `config/unity-project-bootstrap.local.yaml`), followed by repeatable `--config <path>` and
`--set <path=value>` overrides.

Exit codes: `0` on success, `1` when final Unity compilation reports errors, `2` on invalid configuration or failed
bootstrap phase.

## Phases and invariants

- **`prepare`**: incrementally syncs `ExportedProject/{Assets,Packages,ProjectSettings}` and `unity-project/template`
  into `targetDir` (never modifying `.git`), disambiguates case-only ext4-to-NTFS filename collisions as
  `*__case<N>.<ext>` while preserving original `.meta` GUIDs (ranking `MonoBehaviour`/`ScriptableObject` scripts first
  so Unity component filenames stay intact across both `Assets/` sync and script overlays), optionally seeds `ProjectSettings/URPProjectSettings.asset` when
  `urpMaterialVersion` is set and the file is absent, patches `ProjectSettings/ProjectSettings.asset` for RGBM lightmap
  encoding when RGBM lightmaps are detected and `m_BuildTargetGroupLightmapEncodingQuality` is empty, fixes AssetRipper
  `.ogg.meta` `quality: 0` defaults to `0.75`, overlays `primaryAssembly` scripts preserving existing `.cs.meta` GUIDs
  (skipped when `primaryAssembly: null` for pure-`.asmdef` games), installs `localAssemblies` (from `loweredRoot` or an
  optional `sourceDir`, preserving a provided `.asmdef` or generating one) with deterministic `.meta` GUIDs and
  rebinds/removes their stub DLLs (respecting optional `allowUnresolved: true`), replaces `externalPlugins` in-place preserving `.meta` GUIDs, merges `packages` into
  `Packages/manifest.json` (auto-adding `com.unity.2d.sprite` when Sprite assets are present), and deletes
  `removePlugins`.
- **`resolve-packages`**: runs `Tools/unity.sh compile` once to populate `Library/PackageCache` and fails fast if Unity
  Package Manager logs package resolution errors.
- **`rebind`**: unpacks configured `unpackPackageResources` (preserving `asset` and `asset.meta` while rejecting path
  traversal), runs `Sfm.Tools unity rebind` across `rebindPlugins` (plus `BuiltInPackages` from Unity `Editor/Data`,
  optional dummy shader/compute remapping, and optional `--dedup-dummy-shaders`), deletes rebound stub DLLs and their
  `.meta` files, and optionally runs `Sfm.Tools unity fix-serialize-refs` when `fixSerializeRefV1` is enabled.
- **`verify-compile`**: runs `Tools/unity.sh compile` and summarizes `Logs/batch-compile.log` via
  `Sfm.Tools unity parse-log`.

## Verification

```sh
cd tools/deno/unity-project-bootstrap
deno task check
deno task test
```
