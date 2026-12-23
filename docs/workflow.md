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
        recon["reconstructed-cs"] --> polish["polished-cs"]
    end

    subgraph HL2["Hard-Lock #2: Unity Handoff"]
        gate{{"2a–2b: Freeze C# + Bootstrap"}}
        shaders["2c: reconstructed-shaders"]
        anchor{{"2d: Anchor sfm/upstream"}}
        gate --> shaders --> anchor
    end

    subgraph Z3["Stage 3: Ongoing Work"]
        unity["unity-project/sources (standalone LFS)"]
        mods["mods/ & profiles/"]
    end

    orig --> meta
    orig -. "Mono Managed/*.dll" .-> decompiled
    orig --> assets
    orig --> bepinex
    decompiled --> recon
    assets -. index only .-> recon
    polish --> gate
    assets --> gate
    assets --> shaders
    anchor --> unity
    orig --> mods
    bepinex --> mods
    polish -. "reference & XML docs" .-> mods
```

For the detailed per-dataset dependency graph, see [`extracted/README.md`](../extracted/README.md).

## Mutability and change propagation

| Stage | Lock regime | Propagating changes downstream | When it hard-locks |
| --- | --- | --- | --- |
| **Stage 0 — Baseline** (`original/files`, `manifest.json`, `game.yaml`) | **Hard-Lock #1** (locked per version) | Pinned baseline for all downstream stages. To bump to a new game patch, run `./tools/bump-baseline.sh` (rotates prior `decompiled-cs`, `unity-assets`, and `*-reconstruct`/`class-polish` runs into `extracted/.prev-<ver>/` and clears Stage 1/2 `output/` dirs), update `original/files` + `game.yaml`, and regenerate `original/manifest.json` (`--force`). | Immediately for the active version; replaced only via an explicit baseline bump. |
| **Stage 1a — Binary & Code Extraction** (`il2cpp-metadata`, `ida-db`, `cpp2il`, `decompiled-cs`) | **Soft-Lock** once Stage 2 starts | Freely re-runnable before `reconstructed-cs/overrides/` accumulate (for example after updating `vendor/cpp2il`). On `game.scriptingBackend: mono`, only `decompiled-cs` runs (decompiling `original/files/<dataDir>/Managed/*.dll`). | Soft-locks once reconstruction overrides exist (regenerating can shift VAs, file paths, or baseline signatures). Hard-locks at **Hard-Lock #2**. |
| **Stage 1b — Independent Extracts** (`unity-assets`, `bepinex-libs`) | **Independent Soft-Lock** | `unity-assets` can be regenerated freely until Unity Handoff (`reconstruct` only queries its SQLite index). `bepinex-libs` affects only `mods/` (via `./tools/sfm-tools.sh mods sync`) and `decompiled-cs/bepinex-interop`. | `unity-assets` hard-locks at **Hard-Lock #2**. |
| **Stage 2 — Source Loop** (`reconstructed-cs` -> `polished-cs`) | **Replayable** until Unity Handoff | Re-reconstruct or edit classes in `reconstructed-cs` (`reconstruct migrate --prev <ver>` across baseline bumps, using `stale/` as delta references), re-materialize `reconstructed-cs/extract.sh`, migrate plans (`polish migrate --all`), and re-apply or re-polish in `polished-cs/extract.sh`. | **Hard-Lock #2 (Unity Handoff)**; upstream version deltas flow into an active Unity repo only via `sfm-tools unity upgrade`. |
| **Hard-Lock #2 — Unity Handoff** (`2a` Freeze & Init -> `2b` Bootstrap -> `2c` `reconstructed-shaders` -> `2d` Anchor `sfm/upstream`) | **Replayable on `sfm/upstream`** across version bumps | Reconstruct remaining custom `DummyShader` stubs after `unity bootstrap` populates `Library/PackageCache`, commit `overrides/*.{shader,json}` in `extracted/reconstructed-shaders/`, and anchor `sfm/upstream-v<ver>`. Across baseline bumps, run `sfm-tools unity migrate-shaders` → `unity bootstrap --clean` → `shader-reconstruct` (stale/new only) → `sfm-tools unity upgrade`. | Anchoring `sfm/upstream-v<ver>` completes the handoff for the active game version. |
| **Stage 3a — Unity Project** (`unity-project/sources`) | **Ongoing** | All script, scene, prefab, shader, and asset edits live inside the standalone Unity Git LFS repository. | Main repo only advances the pinned submodule commit pointer in `unity-project/sources`. |
| **Stage 3b — Runtime Mods & Profiles** (`mods/`, `profiles/`) | **Independent / Ongoing** | Evolves independently on top of `original/files`, `bepinex-libs`, and reference sources; re-run `./tools/sfm-tools.sh mods sync` after baseline bumps, BepInEx upgrades, or updated `polished-cs/plans/`. Unaffected by Unity Handoff. | Breaks only if Stage 0 (`original/files`) is violated. |

## Execution and exit gates

Live stage checklists live in [`STATUS.md`](../STATUS.md), and concrete execution steps, verification gates, and operator decision points live in [`docs/runbooks/README.md`](runbooks/README.md).
