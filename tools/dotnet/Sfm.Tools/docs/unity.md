# `unity` — Unity reverse-engineering, bootstrap, and project repair

Standalone Unity project bootstrapping, Unity asset SQLite indexing (`unity-assets.sqlite`), in-place Unity YAML GUID rebinding, Addressables catalog decoding, DXBC/HLSL shader extraction, and compiler log diagnostics.

## Commands

### `unity bootstrap`

Bootstraps a standalone Unity Editor project on Windows NTFS from [`extracted/unity-assets/`](../../../../extracted/unity-assets/README.md), [`extracted/polished-cs/`](../../../../extracted/polished-cs/README.md), [`extracted/reconstructed-shaders/`](../../../../extracted/reconstructed-shaders/README.md), [`unity-project/template/`](../../../../unity-project/README.md), and [`vendor/unity-plugins/`](../../../../vendor/unity-plugins/README.md), then resolves UPM packages, rebinds stub plugin and shader GUIDs in-process, overlays verified shader overrides, and verifies clean Unity C# compilation.

```sh
# All four phases end-to-end (prepare -> resolve-packages -> rebind -> verify-compile)
./tools/sfm-tools.sh unity bootstrap

# Single phase, clean sync, dry-run, explicit target directory, or extra config overlays
./tools/sfm-tools.sh unity bootstrap \
  --phase prepare \
  --clean \
  --dry-run \
  --target-dir /mnt/d/Projects/MyGame-unity-project \
  --config path/to/override.yaml
```

Configuration is loaded through the standard `--tool unity-project-bootstrap` layers ([`config.md`](config.md)), with annotated per-game item schemas in [`config/unity-project-bootstrap.yaml`](../../../../config/unity-project-bootstrap.yaml), optional repeatable `--config <path>` YAML/JSON overlays (later files win; relative paths resolve against the repository root), and CLI overrides (`--phase`, `--clean`, `--dry-run`, `--target-dir`, `--repo-root`).

Phases and invariants:

- **`prepare`**: incrementally syncs `ExportedProject/{Assets,Packages,ProjectSettings}` and `unity-project/template` into `targetDir` via `rsync` (never touching `.git`; on Unity `< 2019.1`, skips optional `Assets/Editor/Sfm/{TMP,Addressables}` template assemblies unless the matching UPM package — `com.unity.textmeshpro >= 1.4.0` or `com.unity.addressables` — is declared in `packages` or `ExportedProject/Packages/manifest.json`), overlays `primaryAssembly` (skipped when `null`) and `localAssemblies` (emitting `<name>.asmdef` unless `createAsmdef: false` for predefined Unity assemblies such as `Assembly-CSharp-firstpass`, and rebinding local stub DLLs in-process), replaces `externalPlugins` (supporting optional glob `exclude` lists on directories), merges `packages` into `Packages/manifest.json`, deletes `removePlugins`, and recovers `AudioMixer` exposed parameter names by matching AssetRipper placeholder CRC-32 hashes against C# / IL2CPP string literals.
- **`resolve-packages`**: runs `Tools/unity.sh compile` once (passing `UNITY_EXE` from `unityProject.unityExe` or `UNITY_EXE` env) to populate `Library/PackageCache` (required on Unity `>= 2018.3` when `packages`, `unpackPackageResources`, or `rebindPlugins` is non-empty) and fails fast on UPM resolution errors.
- **`rebind`**: unpacks `unpackPackageResources`, runs `unity rebind` in-process across `rebindPlugins` (plus `BuiltInPackages`, optional dummy shader/compute remapping, and tight-trimmed 1:1 sprite remapping via `remapSprites`), deletes rebound stub DLLs + `.meta`, validates `sourceSha256` and overlays committed overrides from `datasets.reconstructedShadersRoot` (`extracted/reconstructed-shaders/overrides/`, preserving `.shader.meta`), and reports `remainingDummyShaders` still needing reconstruction.
- **`verify-compile`**: runs `Tools/unity.sh compile` and summarizes `Logs/batch-compile.log` in-process via `unity parse-log`.

Exit codes: `0` on success, `1` when final Unity compilation reports errors, `2` on invalid configuration or failed bootstrap phase.

> [!NOTE]
> `unity bootstrap` passes `UNITY_EXE` only to its own `Tools/unity.sh` invocations and does not write `Tools/.env` in `targetDir`. Create `<targetDir>/Tools/.env` from `Tools/.env.example` before running `./Tools/unity.sh` directly.

### `unity upgrade`

Stages a GUID-mapped 3-way merge (`git merge --no-commit` equivalent) between two upstream Git refs (`--from` -> `--to`, where `--to` defaults to `sfm/upstream` and `--from` defaults to `git merge-base HEAD <to>`) onto the active Unity working branch.

```sh
./tools/sfm-tools.sh unity upgrade \
  [--from sfm/upstream-v1.0.0] \
  [--to sfm/upstream-v1.1.0] \
  [--target-dir /path/to/unity] \
  [--dry-run] [--repo-root .]
```

Run after converging the new game version on `sfm/upstream` (see [`docs/workflow.md`](../../../../docs/workflow.md#mutability-and-change-propagation) for the baseline-bump sequence).

Contracts and invariants:

- **Ref selection (`--from` / `--to`)**: `--to` defaults to `sfm/upstream`; `--from` defaults to `git merge-base HEAD <to>`. Both accept annotated tags (`sfm/upstream-v<version>`), branches, or commits. When `baseCommit == targetCommit`, exits `0` with `noUpstreamChanges: true` without touching the working tree or index.
- **Preconditions**: refuses to mutate when `Temp/UnityLockfile` exists, `MERGE_HEAD` is already present, tracked files have uncommitted edits, or the repository is checked out directly on `--to` (untracked user files are ignored and untouched).
- **GUID-keyed 3-way projection**: matches `Assets/` items by `.meta` GUID across `<from> -> <to>` and `HEAD` so reorganized scripts and assets update in-place at their moved paths without creating duplicate GUIDs, protects recovered shaders from being overwritten by upstream `DummyShader` stubs, and stages clean updates/3-way text merges at `.git/index` stage `0` and binary/LFS or text conflicts at stages `1/2/3`.
- **Merge state (`--no-commit`)**: writes `MERGE_HEAD` (`<targetCommit>`) and `MERGE_MSG` via `git rev-parse --git-path` without auto-committing, so the caller can run `./Tools/unity.sh compile` / `verify-shaders` (and resolve any conflicts) before finalizing the 2-parent merge with `git commit`. Exits `0` when `conflicts == 0`, `1` when conflicts require resolution.

### `unity fetch-plugins`

Downloads and verifies pinned external non-UPM Unity plugins declared under `unityPlugins` in [`config/unity-plugins.yaml`](../../../../config/unity-plugins.yaml) (loaded through `--tool unity-plugins`; supports raw `files`, `.zip`/`.nupkg` `archives` verified by SHA-256, and `git` repositories pinned to a 40-character commit SHA). Skips plugins whose `.sfm-spec-sha256` stamp already matches.

```sh
./tools/sfm-tools.sh unity fetch-plugins
./tools/sfm-tools.sh unity fetch-plugins --install-root path/to/install
```

### `unity index`

Builds `unity-assets.sqlite` from [`Sfm.AssetRipper`](../../Sfm.AssetRipper/README.md) outputs (`unity-project/ExportedProject/` and `primary-content/Assets/`), resolving `.meta` GUIDs, `.cs` and `Plugins/*.dll` `MonoScript` IDs (`il2cpp.sqlite` when configured via `datasets.il2cppDatabase`, falling back to PE `TypeDef` metadata + MD4 `fileID`), `GameObject` hierarchies, asset references, resources, shaders, settings, views, and FTS5 indexes.

```sh
./tools/sfm-tools.sh unity index [--data-dir extracted/unity-assets/output] [--output /path/to/unity-assets.sqlite] [--il2cpp-db /path/to/il2cpp.sqlite | --no-il2cpp-db] [--repo-root .]
```

### `unity rebind`

Rewrites Unity YAML asset references in-place inside `<project>/Assets` and `<project>/ProjectSettings`:

- Precompiled DLL `MonoScript` references (`{fileID: MD4(115, ns, type), guid: <dllGuid>, type: 3}`) to `.cs` script GUIDs (`{fileID: 11500000, guid: <csGuid>, type: 3}`), targeting `--dll-meta` files and/or `--dll-meta-dir` directories (minus `--exclude-dll`) and indexing `.cs` files via Roslyn from `--source-dir` (defaults to `<project>/Library/PackageCache` + `<project>/Assets`, plus `--unity-data` `BuiltInPackages` when specified).
- Dummy `.shader`, ComputeShader `.asset`, and 1:1 tight-trimmed standalone `Sprite` `.asset` GUIDs to real `.shader` / `.compute` / native `Texture2D` Single-mode sprites when `--remap-shaders` / `--dummy-shader-dir`, `--remap-computes` / `--dummy-compute-dir`, or `--remap-sprites` is passed, removing remapped copies (+ `.meta`) unless `--dry-run` is set.

```sh
./tools/sfm-tools.sh unity rebind \
  --project /path/to/unity-project \
  [--dll-meta /path/to/Plugin.dll.meta] \
  [--dll-meta-dir /path/to/Assets/Plugins] [--exclude-dll Some.dll] \
  [--source-dir /path/to/sources] [--unity-data /path/to/Editor/Data] \
  [--remap-shaders] [--dummy-shader-dir /path/to/Assets/Shader] \
  [--remap-computes] [--dummy-compute-dir /path/to/Assets/ComputeShader] \
  [--remap-sprites] [--dry-run] [--fail-on-unresolved]
```

### `unity extract-shaders`

Decompresses Unity LZ4 shader blobs from `unity-assets.sqlite` + `primary-content` JSON dumps, extracts representative VS/PS variants, ShaderLab metadata, and pass keywords, and optionally invokes 3Dmigoto (`cmd_Decompiler.exe`) to emit `*.3dmigoto.hlsl` and symbol-annotated `*.annotated.hlsl`. Exits `0` when all matched shaders parse and decompile cleanly, `1` otherwise.

```sh
./tools/sfm-tools.sh unity extract-shaders \
  --unity-db extracted/unity-assets/output/unity-assets.sqlite \
  --primary-root extracted/unity-assets/output \
  --out-dir /tmp/extracted-shaders \
  [--name-prefix "Custom/"] \
  [--shader "FX/Censor"] \
  [--decompiler vendor/3dmigoto/install/cmd_Decompiler.exe]
```

### `unity migrate-shaders`

Validates committed shader overrides (`<slug>.shader` + `<slug>.json` under `datasets.reconstructedShadersRoot`, defaulting to `extracted/reconstructed-shaders/overrides/`) against the active `unity-assets.sqlite` + `primary-content` shader dumps after a game version bump:

- **`keptUnchanged`**: `sourceSha256` matches; refreshes `guid` / `assetPath` in `<slug>.json` if the shader moved or changed GUID upstream (`updatedBindings`).
- **`stashedStale` / `deletedUpstream`**: shader bytecode/properties changed or the shader was removed upstream; moves `<slug>.shader` + `<slug>.json` into sibling gitignored `stale/` so `unity bootstrap --clean` leaves it as a `DummyShader` stub for targeted re-reconstruction.

```sh
./tools/sfm-tools.sh unity migrate-shaders \
  [--overrides-dir extracted/reconstructed-shaders/overrides] \
  [--unity-db extracted/unity-assets/output/unity-assets.sqlite] \
  [--primary-root extracted/unity-assets/output] \
  [--dry-run] [--repo-root .]
```

### `unity scan-shaders`

Scans `Assets/**/*.shader` in a Unity project for shader names, `.shader.meta` GUIDs, `DummyShader` stubs, and resolves the sibling `stale/` directory for `shader-reconstruct`.

```sh
./tools/sfm-tools.sh unity scan-shaders \
  --project /path/to/unity-project \
  [--overrides-dir extracted/reconstructed-shaders/overrides] \
  [--repo-root .]
```

### `unity check-shader`

Compiles a candidate `.shader` with Unity's `UnityShaderCompiler.exe` (`d3d11`, resolving local/package includes and project color-space/lightmap settings), validates `UsePass` declarations, DXBC `VS -> PS` linkage, and material bindings, and verifies headless Direct3D 11 WARP render equivalence against the contract's original game DXBC blobs. Requires Windows `.NET 10` runtime (`dotnet.exe` on Windows `PATH`, checked by `./tools/doctor.sh`). Exits `0` when passed, `1` when verification fails, `2` on invalid input or tool error.

```sh
./tools/sfm-tools.sh unity check-shader \
  --contract /path/to/contract.json \
  --shader /path/to/candidate.shader \
  [--unity-dir /path/to/UnityEditorRoot] \
  [--project-dir /path/to/UnityProject] \
  [--color-space gamma|linear] \
  [--lightmap-encoding hdr|rgbm|dldr] \
  [--dump-dxbc-dir /path/to/compiled-dxbc] \
  [--timeout 60] \
  [--repo-root .]
```

### `unity decompile-dxbc`

Decompiles a single `.dxbc` blob with 3Dmigoto (`cmd_Decompiler.exe`) and optionally annotates registers from a stage bindings JSON. Exits `0` on success, `1` when decompilation fails, `2` on invalid input.

```sh
./tools/sfm-tools.sh unity decompile-dxbc \
  --dxbc /path/to/p0_ps_base.dxbc \
  [--bindings /path/to/p0_ps_base.bindings.json] \
  [--decompiler vendor/3dmigoto/install/cmd_Decompiler.exe]
```

### `unity decode-addressables`

Decodes an Addressables `catalog.json` into a JSON manifest (`localizationSettingsPath`, `entries`, `groups`) matched against `<project>/Assets` by `.meta` GUID.

```sh
./tools/sfm-tools.sh unity decode-addressables \
  --catalog original/files/MyGame_Data/StreamingAssets/aa/catalog.json \
  --project /path/to/unity-project \
  --out-manifest /tmp/addressables-manifest.json \
  [--dry-run]
```

### `unity parse-log`

Summarizes C# compiler errors and warnings from a Unity Editor batch-compile log file.

```sh
./tools/sfm-tools.sh unity parse-log --log /path/to/batch-compile.log
```
