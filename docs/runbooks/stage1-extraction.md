# Stage 1 Runbook — Static Extraction

Run all Stage 1a and Stage 1b recipes in dependency order with safe parallelism, then triage the extracted SQLite databases to prepare Stage 2 and Stage 3.

Dataset dependency graph and per-recipe contracts live in [`extracted/README.md`](../../extracted/README.md).

> [!WARNING]
> **Soft-Lock rule:** Once Stage 2 overrides accumulate under `extracted/reconstructed-cs/overrides/`, do not regenerate Stage 1a datasets (`il2cpp-metadata`, `ida-db`, `cpp2il`, `decompiled-cs`) without explicit operator agreement.

## 1. Pre-flight check

Run `./tools/doctor.sh` and confirm `0 failed`:
- `original/files/` and `original/manifest.json` present.
- `IDA Pro 9.5 MCP` reachable at `mcp.idaPro.url` (if `[WARN]`, ask the operator to start IDA Pro MCP before Wave 2).
- `profiles.localDir` configured on Windows NTFS (`/mnt/<drive>/...`).
- Core vendor tools installed (`il2cpp-dumper`, `cpp2il`, `ilspy`, `asset-ripper`).

## 2. Execute extraction in 4 waves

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

### Wave 2 (run in parallel after `il2cpp-metadata` and `BepInEx` finish)
```bash
./extracted/ida-db/extract.sh
./extracted/bepinex-libs/extract.sh
```
- `ida-db` typically takes 10–25 minutes on a ~40 MB `GameAssembly.dll` (confirm with the operator if a much larger binary is expected to exceed 30 minutes). Monitor per-phase progress in `extracted/ida-db/.extract.*/extract.log`.
- `bepinex-libs` launches the game briefly on Windows NTFS to generate `output/core/` and `output/interop/`. If it hangs without creating `BepInEx/LogOutput.log`, verify the run directory resolves to `/mnt/<drive>/...` (never `\\wsl.localhost\...`).

### Wave 3 (after `ida-db` finishes)
```bash
./extracted/cpp2il/extract.sh
```

### Wave 4 (after `cpp2il` and `bepinex-libs` finish)
```bash
./extracted/decompiled-cs/extract.sh
```

## 3. Dataset triage (prepares Stage 2 & Stage 3)

Run read-only queries against both SQLite indexes:

1. **`extracted/il2cpp-metadata/output/il2cpp.sqlite`**:
   - Group non-Unity/non-BCL `types` by `image` with total and top-level type counts.
   - Separate first-party game assemblies (`Assembly-CSharp` and/or modular `.asmdef` assemblies) from third-party libraries, UPM packages, and Asset Store plugins to propose `config/reconstruct.yaml` (`reconstruct.userAssemblies`) for Stage 2.
2. **`extracted/unity-assets/output/unity-assets.sqlite`**:
   - List custom shaders (`shaders` table) and identify the render pipeline (Built-in RP, URP, HDRP) plus major packages (`TextMeshPro`, `PostProcessing`, `Addressables`, `Localization`, `InputSystem`).
   - Check `extracted/decompiled-cs/output/extract.log` for decompiler exception counts.

## 4. Large-artifact storage choice & exit check

1. Check disk sizes of heavy Stage 1 outputs (`extracted/ida-db/output/GameAssembly.dll.i64` often exceeds 500 MB–1 GB; `bepinex-libs` tar via `sfm-tools lfs pack` can exceed 50 MB). Ask the operator before committing >50 MB:
   - **Mode A (Git LFS)**: commit `.i64` / LFS tar archives so fresh clones skip re-running `ida-db`.
   - **Mode B (Local only)**: ignore `/output/` in `extracted/ida-db/.gitignore` and keep the local `.i64` + `.bak` (re-running `ida-db/extract.sh` on a fresh clone).
2. Check off Stage 1a and Stage 1b in [`STATUS.md`](../../STATUS.md) and commit tracking changes.
3. Report per-step durations, assembly/type counts, shader/pipeline findings, and the proposed `reconstruct.userAssemblies` list before entering [Stage 2: Source Loop](stage2-source-loop.md) (or [Stage 3b: Runtime Mods](stage3-mods.md) if jumping straight to a runtime mod).
