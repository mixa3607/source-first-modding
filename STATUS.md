# Pipeline Status

Stage tracking for the active game baseline declared in [`game.yaml`](game.yaml).
Stage lock rules live in [`docs/workflow.md`](docs/workflow.md); execution gates live in [`docs/runbooks/README.md`](docs/runbooks/README.md).

## Stage 0 — Baseline (Hard-Lock #1)

- [ ] `original/files/` verified with `original/manifest.json` (`./original/check.sh`)
- [ ] `game.yaml` configured (`game.name`, `game.version`, `game.exeName`, `game.dataDir`, `game.unityVersion`, `game.scriptingBackend`)
- [ ] Local providers and secrets configured in gitignored `game.local.yaml`

## Stage 1 — Static Extraction (Soft-Lock)

### Stage 1a — Binary & code extraction
- [ ] `extracted/il2cpp-metadata` (`il2cpp` only)
- [ ] `extracted/ida-db` (`il2cpp` only)
- [ ] `extracted/cpp2il` (`il2cpp` only)
- [ ] `extracted/decompiled-cs`

### Stage 1b — Independent extracts
- [ ] `extracted/unity-assets`
- [ ] `extracted/bepinex-libs`

## Stage 2 — Source Loop (Replayable until Unity Handoff)

- [ ] `extracted/reconstructed-cs`
- [ ] `extracted/polished-cs`

## Hard-Lock #2 — Unity Handoff

- [ ] **2a — Freeze & init**: Static C# pipeline frozen at baseline Git tag; NTFS Unity repo initialized
- [ ] **2b — Bootstrap**: Standalone Unity Editor repo bootstrapped (`0` compile errors, UPM/compute/shader rebind complete)
- [ ] **2c — Custom shaders**: Remaining `DummyShader` stubs reconstructed & verified (`0` DummyShaders, `verify-shaders` clean; overrides tracked in `extracted/reconstructed-shaders/overrides/` for future baselines)
- [ ] **2d — Anchor `sfm/upstream`**: Converged handoff baseline committed, `sfm/upstream` + `sfm/upstream-v<version>` tagged, and `unity-project/sources` pinned

> [!IMPORTANT]
> Once Unity Handoff is completed, Stages 0–2 are hard-locked for the Unity project. Do not regenerate `extracted/` expecting changes to flow into `unity-project/sources`; ongoing Unity fixes belong directly in the standalone Unity repository.

## Stage 3 — Ongoing Work

- [ ] **Unity project** (`unity-project/sources`) — active development in standalone Git LFS repository
- [ ] **Runtime mods & profiles** (`mods/`, `profiles/`) — active development (independent of Unity handoff)
