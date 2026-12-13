# Pipeline Workflow and Stage Locks

**SFM (Source-First Modding)** recovers compiling, verified C# sources from a compiled Unity game (`game.scriptingBackend: il2cpp | mono`) first, then builds downstream work — a standalone Unity Editor project and/or runtime mods — from real source code rather than empty `DummyDll` stubs.

Runtime mods (BepInEx) can technically be authored before full reconstruction finishes, but the workshop assumes sources come first and stay traceable back to the frozen game baseline.

## Pipeline stages and lock boundaries

The workflow is split into four zones separated by **two irreversible hard-lock gates** (one-way doors):

```mermaid
flowchart LR
    subgraph Z0["Stage 0: Baseline (Hard-Lock #1)"]
        orig["original/files + game.yaml"]
    end

    subgraph Z1["Stage 1: Static Extraction (Soft-Lock)"]
        meta["il2cpp-metadata & ida-db (IL2CPP only)"]
        cpp["cpp2il (IL2CPP only)"]
        bepinex["bepinex-libs"]
        decompiled["decompiled-cs"]
        assets["unity-assets"]
        meta --> cpp
        cpp --> decompiled
        bepinex -. IL2CPP interop .-> decompiled
    end

    subgraph Z2["Stage 2: Source Loop (Replayable)"]
        recon["reconstructed-cs"] --> polish["polished-cs"] --> lower["lowered-cs"]
    end

    gate{{"Hard-Lock #2: Unity Handoff"}}

    subgraph Z3["Stage 3: Ongoing Work"]
        unity["unity-project/sources (standalone LFS)"]
        mods["mods/ & profiles/"]
    end

    orig --> meta
    orig -. Mono Managed/*.dll .-> decompiled
    orig --> assets
    orig --> bepinex
    decompiled --> recon
    assets -. index only .-> recon
    lower --> gate
    assets --> gate
    gate --> unity
    orig --> mods
    bepinex --> mods
    lower -. reference .-> mods
```

For the detailed per-dataset dependency graph, see [`extracted/README.md`](../extracted/README.md).

## Mutability and change propagation

| Stage | Lock regime | Propagating changes downstream | When it hard-locks |
| --- | --- | --- | --- |
| **Stage 0 — Baseline** (`original/files`, `manifest.json`, `game.yaml`) | **Hard-Lock #1** (locked from init) | None — immutable root of all downstream data. | Immediately. Game version bumps are not supported; replacing game binaries invalidates addresses, metadata, IDB, asset GUIDs, and overrides. |
| **Stage 1a — Binary & Code Extraction** (`il2cpp-metadata`, `ida-db`, `cpp2il`, `decompiled-cs`) | **Soft-Lock** once Stage 2 starts | Freely re-runnable before `reconstructed-cs/overrides/` accumulate (for example after updating `vendor/cpp2il`). On `game.scriptingBackend: mono`, only `decompiled-cs` runs (decompiling `original/files/<dataDir>/Managed/*.dll`). | Soft-locks once reconstruction overrides exist (regenerating can shift VAs, file paths, or baseline signatures). Hard-locks at **Hard-Lock #2**. |
| **Stage 1b — Independent Extracts** (`unity-assets`, `bepinex-libs`) | **Independent Soft-Lock** | `unity-assets` can be regenerated freely until Unity Handoff (`reconstruct` only queries its SQLite index). `bepinex-libs` affects only `mods/` and `decompiled-cs/bepinex-interop`. | `unity-assets` hard-locks at **Hard-Lock #2**. |
| **Stage 2 — Source Loop** (`reconstructed-cs` -> `polished-cs` -> `lowered-cs`) | **Replayable** until Unity Handoff | Re-reconstruct or edit classes in `reconstructed-cs`, re-materialize `reconstructed-cs/extract.sh`, re-apply or re-polish affected plans in `polished-cs/extract.sh`, and deterministically rebuild `lowered-cs/extract.sh`. | **Hard-Lock #2 (Unity Handoff).** There is no automated merge from `extracted/` back into an active Unity project. |
| **Stage 3a — Unity Project** (`unity-project/sources`) | **Ongoing** | All script, scene, prefab, shader, and asset edits live inside the standalone Unity Git LFS repository. | Main repo only advances the pinned submodule commit pointer in `unity-project/sources`. |
| **Stage 3b — Runtime Mods & Profiles** (`mods/`, `profiles/`) | **Independent / Ongoing** | Evolves independently on top of `original/files`, `bepinex-libs`, and reference sources; unaffected by Unity Handoff. | Breaks only if Stage 0 (`original/files`) is violated. |

## Stage exit criteria (when a stage is locked)

Track live progress for the active game in [`STATUS.md`](../STATUS.md).

### Stage 0 — Baseline
- `original/files/` contains the untouched game distribution and `./original/check.sh` passes.
- [`game.yaml`](../game.yaml) defines `game.*` (including `game.scriptingBackend: il2cpp | mono`), `datasets.*`, and (for IL2CPP) `mcp.idaPro.url` and `opencode.*`.
- Local secrets and providers are configured in gitignored `game.local.yaml`.

### Stage 1 — Static Extraction
- **Stage 1a**: on `il2cpp`, [`il2cpp-metadata`](../extracted/il2cpp-metadata/README.md), [`ida-db`](../extracted/ida-db/README.md), [`cpp2il`](../extracted/cpp2il/README.md), and [`decompiled-cs`](../extracted/decompiled-cs/README.md) materialize cleanly into `output/`; on `mono`, only `decompiled-cs` runs (`output/managed/`) and the IL2CPP datasets are marked N/A.
- **Stage 1b**: [`unity-assets`](../extracted/unity-assets/README.md) builds `unity-assets.sqlite` and `ExportedProject`; [`bepinex-libs`](../extracted/bepinex-libs/README.md) extracts backend-matching BepInEx `core/` (and `interop/` on `il2cpp`) assemblies (requires [`mods/BepInEx--BepInEx`](../mods/BepInEx--BepInEx/README.md)).

### Stage 2 — Source Loop
- **Reconstruct**: on `il2cpp`, target assemblies pass [`reconstruct check`](../tools/Sfm.Tools/docs/reconstruct.md) via [`class-reconstruct`](../tools/deno/class-reconstruct/README.md) (with any binary-specific `/OPT:ICF` exceptions declared in `config/reconstruct.yaml`), are exported into `extracted/reconstructed-cs/overrides/` + `manifests/`, and materialize cleanly via [`extracted/reconstructed-cs/extract.sh`](../extracted/reconstructed-cs/README.md). On `mono`, clean `reconstruct.userAssemblies` copy straight from `decompiled-cs/output/managed/`, while obfuscated or ILSpy-broken classes can be repaired through the same [`class-reconstruct`](../tools/deno/class-reconstruct/README.md) + `reconstruct export` flow (against `datasets.managedDir` without IDA Pro) before materializing via [`extracted/reconstructed-cs/extract.sh`](../extracted/reconstructed-cs/README.md).
- **Polish**: target files pass IL-equivalence verification via [`class-polish`](../tools/deno/class-polish/README.md) and [`polish`](../tools/Sfm.Tools/docs/polish.md), are exported into `extracted/polished-cs/plans/` + `manifests/`, and materialize cleanly via [`extracted/polished-cs/extract.sh`](../extracted/polished-cs/README.md) (on `mono`, optional pass-through when `plans/` is absent).
- **Lower**: [`extracted/lowered-cs/extract.sh`](../extracted/lowered-cs/README.md) lowers every target assembly to `game.langVersion` with zero syntax or compile errors via [`sfm-tools lower`](../tools/Sfm.Tools/docs/lower.md).

### Hard-Lock #2 — Unity Handoff
- A freeze Git tag (for example `unity-baseline-v<version>`) marks the final `extracted/` baseline.
- The standalone Unity Editor project is bootstrapped on Windows NTFS from `extracted/unity-assets` + `extracted/lowered-cs` via [`tools/deno/unity-project-bootstrap`](../tools/deno/unity-project-bootstrap/README.md) and pinned via `unity-project/sources` (see [`unity-project/README.md`](../unity-project/README.md)).
- Stages 0–2 are marked locked in [`STATUS.md`](../STATUS.md).

### Stage 3 — Ongoing Work
- **Unity project**: ongoing fixes, shader/asset work, audits, smoke tests, and standalone builds happen inside the standalone Unity repository.
- **Mods & profiles**: runtime mods live in [`mods/`](../mods/README.md) and launch via layered profiles in [`profiles/`](../profiles/README.md) (`./tools/sfm-tools.sh profile run`).
