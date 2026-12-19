# `unity` — Unity reverse-engineering, bootstrap, and project repair

Standalone Unity project bootstrapping, Unity asset SQLite indexing (`unity-assets.sqlite`), in-place Unity YAML GUID rebinding, Addressables catalog decoding, DXBC/HLSL shader extraction, and compiler log diagnostics. C# syntax lowering lives under [`lower`](lower.md).

## Commands

### `unity bootstrap`

Bootstraps a standalone Unity Editor project on Windows NTFS from [`extracted/unity-assets/`](../../../../extracted/unity-assets/README.md), [`extracted/lowered-cs/`](../../../../extracted/lowered-cs/README.md), [`unity-project/template/`](../../../../unity-project/README.md), and [`vendor/unity-plugins/`](../../../../vendor/unity-plugins/README.md), then resolves UPM packages, rebinds stub plugin and shader GUIDs in-process, and verifies clean Unity C# compilation.

```sh
# All four phases end-to-end (prepare -> resolve-packages -> rebind -> verify-compile)
./tools/sfm-tools.sh unity bootstrap

# Single phase, dry-run, explicit target directory, or extra config overlays
./tools/sfm-tools.sh unity bootstrap \
  --phase prepare \
  --dry-run \
  --target-dir /mnt/d/Projects/MyGame-unity-project \
  --config path/to/override.yaml
```

Configuration is loaded through the standard `--tool unity-project-bootstrap` layers ([`config.md`](config.md)), with annotated per-game item schemas in [`config/unity-project-bootstrap.yaml`](../../../../config/unity-project-bootstrap.yaml), optional repeatable `--config <path>` YAML/JSON overlays (later files win; relative paths resolve against the overlay file's directory), and CLI overrides (`--phase`, `--dry-run`, `--target-dir`, `--repo-root`).

Phases and invariants:

- **`prepare`**: incrementally syncs `ExportedProject/{Assets,Packages,ProjectSettings}` and `unity-project/template` into `targetDir` via `rsync` (never touching `.git`), overlays `primaryAssembly` (skipped when `null`) and `localAssemblies` (rebinding local assemblies in-process), replaces `externalPlugins`, merges `packages` into `Packages/manifest.json`, and deletes `removePlugins`.
- **`resolve-packages`**: runs `Tools/unity.sh compile` once (passing `UNITY_EXE` from `unityProject.unityExe` or `UNITY_EXE` env) to populate `Library/PackageCache` and fails fast on UPM resolution errors.
- **`rebind`**: unpacks `unpackPackageResources`, runs `unity rebind` in-process across `rebindPlugins` (plus `BuiltInPackages` and optional dummy shader/compute remapping, deleting remapped shadowed shader/compute copies), and deletes rebound stub DLLs + `.meta`.
- **`verify-compile`**: runs `Tools/unity.sh compile` and summarizes `Logs/batch-compile.log` in-process via `unity parse-log`.

Exit codes: `0` on success, `1` when final Unity compilation reports errors, `2` on invalid configuration or failed bootstrap phase.

> [!NOTE]
> `unity bootstrap` passes `UNITY_EXE` only to its own `Tools/unity.sh` invocations and does not write `Tools/.env` in `targetDir`. Create `<targetDir>/Tools/.env` from `Tools/.env.example` before running `./Tools/unity.sh` directly.

### `unity fetch-plugins`

Downloads and verifies pinned external non-UPM Unity plugins declared in [`vendor/unity-plugins/plugins.yaml`](../../../../vendor/unity-plugins/plugins.yaml) (raw `files`, `.zip`/`.nupkg` `archives` verified by SHA-256, and `git` repositories pinned to a 40-character commit SHA). Rejects path traversal and symlinks, stages installs atomically, and skips plugins whose files or `.sfm-plugin-stamp.json` hashes already match.

```sh
./tools/sfm-tools.sh unity fetch-plugins
./tools/sfm-tools.sh unity fetch-plugins --manifest path/to/plugins.yaml --install-root path/to/install
```

### `unity index`

Builds `unity-assets.sqlite` from [`Sfm.AssetRipper`](../../Sfm.AssetRipper/README.md) outputs (`unity-project/ExportedProject/` and `primary-content/Assets/`), resolving `.meta` GUIDs, `.cs` and `Plugins/*.dll` `MonoScript` IDs (`il2cpp.sqlite` when configured via `datasets.il2cppDatabase`, falling back to PE `TypeDef` metadata + MD4 `fileID`), `GameObject` hierarchies, `asset_refs`, `resources`, `shaders`, `settings`, views (`v_gameobjects`, `v_components`, `v_monobehaviours`, `v_refs`), and FTS5 tables (`fts_assets`, `fts_gameobjects`, `fts_components`, `fts_shaders`).

```sh
./tools/sfm-tools.sh unity index
./tools/sfm-tools.sh unity index --data-dir extracted/unity-assets/output [--output /path/to/unity-assets.sqlite] [--il2cpp-db /path/to/il2cpp.sqlite | --no-il2cpp-db]
```

### `unity rebind`

Rewrites Unity YAML asset references in-place inside `<project>/Assets`:

- Precompiled DLL `MonoScript` references (`{fileID: MD4(115, ns, type), guid: <dllGuid>, type: 3}`) to `.cs` script GUIDs (`{fileID: 11500000, guid: <csGuid>, type: 3}`), indexing top-level C# classes via Roslyn from `--source-dir` (defaults to `<project>/Assets` and `<project>/Library/PackageCache`, plus `--unity-data` `BuiltInPackages` when specified).
- Dummy `.shader` and ComputeShader `.asset` GUIDs to real `.shader` / `.compute` assets when `--dummy-shader-dir` or `--dummy-compute-dir` is passed, removing the remapped dummy/shadowed copies (+ `.meta`) when not `--dry-run`.

```sh
./tools/sfm-tools.sh unity rebind \
  --project /path/to/unity-project \
  --dll-meta /path/to/unity-project/Assets/Plugins/SomePlugin.dll.meta \
  --dry-run --fail-on-unresolved
```

### `unity extract-shaders`

Decompresses Unity LZ4 shader blobs from `unity-assets.sqlite` + `primary-content` JSON dumps, parses VS/PS `ShaderSubProgram` parameter layouts, detects co-occurring pass keywords for `#pragma multi_compile` splitting, and optionally invokes 3Dmigoto (`cmd_Decompiler.exe`) to emit `*.3dmigoto.hlsl` and symbol-annotated `*.annotated.hlsl`.

```sh
./tools/sfm-tools.sh unity extract-shaders \
  --unity-db extracted/unity-assets/output/unity-assets.sqlite \
  --primary-root extracted/unity-assets/output \
  --out-dir /tmp/extracted-shaders \
  --name-prefix "Custom/" --name-prefix "Shader Graphs/"
```

### `unity decode-addressables`

Decodes an Addressables `catalog.json` into a JSON manifest (`localizationSettingsPath`, `entries`, `groups`) matched against `<project>/Assets` by `.meta` GUID.

```sh
./tools/sfm-tools.sh unity decode-addressables \
  --catalog original/files/MyGame_Data/StreamingAssets/aa/catalog.json \
  --project /path/to/unity-project \
  --out-manifest /tmp/addressables-manifest.json \
  --dry-run
```

### `unity parse-log`

Summarizes C# compiler errors and warnings from a Unity Editor batch-compile log file.

```sh
./tools/sfm-tools.sh unity parse-log --log /path/to/batch-compile.log
```
