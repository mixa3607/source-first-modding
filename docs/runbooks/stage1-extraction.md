# Stage 1 Runbook — Static Extraction

Run all Stage 1a and Stage 1b recipes in dependency order with safe parallelism, then triage the extracted SQLite databases to prepare Stage 2 and Stage 3.

Dataset dependency graph and per-recipe contracts live in [`extracted/README.md`](../../extracted/README.md).

> [!WARNING]
> **Soft-Lock rule:** Once Stage 2 overrides accumulate under `extracted/reconstructed-cs/overrides/`, do not regenerate Stage 1a datasets (`il2cpp-metadata`, `ida-db`, `cpp2il`, `decompiled-cs`) without explicit operator agreement.

## 1. Pre-flight check

Run `./tools/doctor.sh` and confirm `0 failed`, baseline present, and required vendor tools installed. On `game.scriptingBackend: il2cpp`, also confirm `IDA Pro 9.5 MCP` is reachable at `mcp.idaPro.url` (if `[WARN]`, ask the operator to start IDA Pro MCP with the repo mounted at the same POSIX path before Wave 2). On `game.scriptingBackend: mono`, IDA MCP, `il2cpp-metadata`, `ida-db`, and `cpp2il` are skipped.

## 2. Execute extraction

### Mono backend (`game.scriptingBackend: mono`)

All three Stage 1 recipes (`decompiled-cs`, `unity-assets`, and `BepInEx` build -> `bepinex-libs`) are independent of IDA Pro and run in two waves:

```mermaid
flowchart LR
    subgraph W1["Wave 1 (parallel)"]
        dec["decompiled-cs (Managed/*.dll)"]
        bepBuild["mods/BepInEx--BepInEx/build.sh"]
        assets["unity-assets"]
    end

    subgraph W2["Wave 2"]
        bepLibs["bepinex-libs (NTFS launch)"]
    end

    bepBuild --> bepLibs
```

1. **Wave 1 (parallel)**: `./extracted/decompiled-cs/extract.sh`, `./mods/BepInEx--BepInEx/build.sh`, `./extracted/unity-assets/extract.sh`.
2. **Wave 2 (after `BepInEx` finishes)**: `./extracted/bepinex-libs/extract.sh` (launches the game briefly on Windows NTFS to verify `BepInEx.Unity.Mono` chainloader startup and capture `output/core/` + `output/LogOutput.log`).
3. Mark `il2cpp-metadata`, `ida-db`, and `cpp2il` as N/A in `STATUS.md`.

### IL2CPP backend (`game.scriptingBackend: il2cpp`) — 4 waves

Respect two hard concurrency constraints:
1. **Only one IDA MCP job at a time** — `ida-db` must finish completely before `cpp2il` exports IDA hints.
2. **`bepinex-libs` requires `mods/BepInEx--BepInEx/build.sh` to finish first** and `profiles.localDir` to point to Windows NTFS.

```mermaid
flowchart LR
    subgraph W1["Wave 1 (parallel)"]
        meta["il2cpp-metadata"]
        bepBuild["mods/BepInEx--BepInEx/build.sh"]
        assets["unity-assets"]
    end

    subgraph W2["Wave 2 (parallel)"]
        ida["ida-db (IDA MCP)"]
        bepLibs["bepinex-libs (NTFS launch)"]
    end

    subgraph W3["Wave 3"]
        cpp["cpp2il (IDA MCP)"]
    end

    subgraph W4["Wave 4"]
        dec["decompiled-cs"]
    end

    meta --> ida
    bepBuild --> bepLibs
    ida --> cpp
    cpp --> dec
    bepLibs --> dec
```

### Wave 1 (run in parallel)
```bash
./extracted/il2cpp-metadata/extract.sh
./mods/BepInEx--BepInEx/build.sh
./extracted/unity-assets/extract.sh
```
- If the game encrypts asset bundles, add an executable `extracted/unity-assets/hooks/prepare-input.sh` pre-extract hook (see [`extracted/unity-assets/README.md`](../../extracted/unity-assets/README.md)) without touching `original/files/`.

### Wave 2 (run in parallel after `il2cpp-metadata` and `BepInEx` finish)
```bash
./extracted/ida-db/extract.sh
./extracted/bepinex-libs/extract.sh
```
- `ida-db` typically takes 10–25 minutes on a ~40 MB `GameAssembly.dll`. Monitor per-phase progress in `extracted/ida-db/.extract.*/extract.log`.
- `bepinex-libs` **launches the game briefly on Windows NTFS** (and downloads Unity base libs on first run) to generate `output/core/` and `output/interop/`. Give the operator a heads-up so they do not manually close the game window.
  - If it hangs without creating `BepInEx/LogOutput.log`, verify the run directory resolves to `/mnt/<drive>/...` (never `\\wsl.localhost\...`).
  - If the game exits immediately before `interop/` finishes, check for Steam DRM/relaunch behavior (ensure the Steam client is running and `steam_appid.txt` is present if required).

### Wave 3 (after `ida-db` finishes)
```bash
./extracted/cpp2il/extract.sh
```

### Wave 4 (after `cpp2il` and `bepinex-libs` finish)
```bash
./extracted/decompiled-cs/extract.sh
```

> [!NOTE]
> Extraction recipes refuse to overwrite an existing `output/` and keep `.extract.XXXXXX/` on failure. After diagnosing a failed run from its `.extract.*/` log, delete that temporary directory before retrying.

## 3. Dataset triage (prepares Stage 2 & Stage 3)

Run read-only queries against the extracted SQLite indexes:

1. **Assembly classification** (`extracted/il2cpp-metadata/output/il2cpp.sqlite` on `il2cpp`, or `<DataDir>/Managed/*.dll` + `<DataDir>/ScriptingAssemblies.json` on `mono`):
   - Group non-Unity/non-BCL types by assembly with total and top-level type counts.
   - Separate first-party game assemblies (`Assembly-CSharp` and/or modular `.asmdef` assemblies) from third-party libraries, UPM packages, and Asset Store plugins to propose `config/reconstruct.yaml` (`reconstruct.userAssemblies`) for Stage 2.
2. **`extracted/unity-assets/output/unity-assets.sqlite`**:
   - List custom shaders (`shaders` table) and identify the render pipeline (Built-in RP, URP, HDRP) plus major packages (`TextMeshPro`, `PostProcessing`, `Addressables`, `Localization`, `InputSystem`).
   - Check `extracted/decompiled-cs/output/extract.log` for decompiler exception counts.

## 4. Storage choice, LFS packing & exit check

1. Because `extracted/bepinex-libs/output/` is gitignored, pack it into its Git LFS archive if you want fresh clones to skip re-running `bepinex-libs` (needed for `decompiled-cs`, `mods sync`, or `profile compile-eval`; building `SfmMods` itself only needs the committed `refs/*.nupkg` and `Game.props`):
   ```bash
   ./tools/sfm-tools.sh lfs pack bepinex-libs
   ```
2. Check disk sizes of heavy Stage 1 outputs (`extracted/ida-db/output/GameAssembly.dll.i64` often exceeds 500 MB–1 GB; `extracted/bepinex-libs/output.tar` can exceed 50 MB) and choose storage with the operator:
   - **Mode A (Git LFS)**: commit `.i64` / `output.tar` so fresh clones skip re-running `ida-db` / `bepinex-libs`.
   - **Mode B (Local only)**: ignore `/output/` in `extracted/ida-db/.gitignore` and keep the local `.i64` + `.bak` (re-running `ida-db/extract.sh` on a fresh clone).
3. Check off Stage 1a and Stage 1b in [`STATUS.md`](../../STATUS.md) and commit tracking changes.
4. Report per-step durations, assembly/type counts, shader/pipeline findings, and the proposed `reconstruct.userAssemblies` list before entering [Stage 2: Source Loop](stage2-source-loop.md) (or [Stage 3b: Runtime Mods](stage3-mods.md) if jumping straight to a runtime mod).
