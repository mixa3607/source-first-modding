# SFM Operator Runbooks

Operational playbooks for driving a Windows x64 Unity game (`game.scriptingBackend: il2cpp | mono`) end-to-end through Source-First Modding — from raw game binaries to recovered C# sources, a standalone Unity Editor project, and runtime BepInEx mods.

Architectural rules and stage lock contracts live in [`docs/workflow.md`](../workflow.md); host prerequisites live in [`docs/setup.md`](../setup.md); CLI flags and config schemas live beside their owning components.

## 1. Triage current state

Before taking action on any pipeline request:

1. Read [`STATUS.md`](../../STATUS.md) and [`game.yaml`](../../game.yaml).
2. Run `./tools/doctor.sh` to check host prerequisites, NTFS path locality, IDA MCP reachability, Unity Editor, and installed vendor tools.
3. Check [`AGENTS.md`](../../AGENTS.md) for project-specific boundaries.
4. At onboarding, optionally offer to track stage metrics and toolkit friction under `research/YYYY-MM-DD-<topic>/README.md` (skip by default for normal runs; useful for toolkit evaluation, backports, or bug reports).

## 2. Route to the active stage

Follow the runbook matching the first incomplete gate in [`STATUS.md`](../../STATUS.md):

| Stage | Exit gate in `STATUS.md` | Runbook |
| --- | --- | --- |
| **Stage 0 — Baseline** | `original/files/` verified, `game.yaml` + `game.local.yaml` configured, core `vendor/*` installed | [Stage 0: Onboarding](stage0-onboarding.md) |
| **Stage 1 — Static Extraction** | `decompiled-cs`, `unity-assets`, `bepinex-libs` (plus `il2cpp-metadata`, `ida-db`, `cpp2il` on `il2cpp`) | [Stage 1: Static Extraction](stage1-extraction.md) |
| **Stage 2 — Source Loop** | `reconstructed-cs`, `polished-cs` | [Stage 2: Source Loop](stage2-source-loop.md) |
| **Hard-Lock #2 — Unity Handoff** | `2a` Freeze Git tag & init repo → `2b` `unity bootstrap` (`0` compile errors) → `2c` `reconstructed-shaders` (`0` DummyShaders) → `2d` Anchor `sfm/upstream` | [Hard-Lock #2: Unity Handoff](unity-handoff.md) |
| **Stage 3a — Unity Recovery** | Dynamic TMP fonts, Addressables, `StandaloneWindows64` build, Phase A + Phase B bug hunting | [Stage 3a: Unity Recovery](stage3-unity-recovery.md) |
| **Stage 3b — Runtime Mods** | BepInEx mod (`IL2CPP` or `Mono`) in `mods/` + verified NTFS profile in `profiles/` | [Stage 3b: Runtime Mods](stage3-mods.md) |

> [!TIP]
> **Two-track rule:** Stage 3b (runtime BepInEx mods) depends only on Stage 1b (`bepinex-libs` + `BepInEx` payload) and can start before Stage 2 or Hard-Lock #2 if the user wants an immediate mod. However, Stage 2 recovered sources make Harmony target selection dramatically more reliable.

Whenever invoking Windows executables (`Unity.exe`, `git.exe`, game `.exe`), PowerShell, or heavy operations on `/mnt/<drive>/...`, follow [WSL ↔ Windows Interop](wsl-windows-interop.md).

## 3. Stage-specific operator decisions

In addition to repository-wide rules in [`AGENTS.md`](../../AGENTS.md) (baseline immutability, >50 MB commits, >30 min runs, paid external APIs, host software installs), propose a concrete default and confirm these stage decisions before proceeding:

- **Hard-Lock #1 (Stage 0)**: Choose baseline storage (pinned `fetch.sh`, Git LFS, or local-only untracked for large commercial/Steam builds).
- **Soft-Lock (Stage 1a)**: Never regenerate `il2cpp-metadata`, `ida-db`, `cpp2il`, or `decompiled-cs` after `extracted/reconstructed-cs/overrides/` accumulate.
- **Stage 2 scope & strategy**: Confirm providers/models in `game.local.yaml`, assembly scope (exclude OSS/UPM vs full run), and errors-first vs full reconstruction with estimated wall time and quota/cost.
- **Hard-Lock #2 (Unity Handoff)**: Confirm Stage 2 exit criteria, freeze tag name, Unity repo topology (separate submodule repo vs orphan branch), Git LFS toggle, and custom shader reconstruction quota/model before running `2c`.
- **Stage 3a heavy fan-out & live launches**: Confirm before fanning out heavy Phase A audits so quota burn is expected, and **always separately** before Phase B live visual parity (which launches game executables on the desktop).

## 4. Stage completion hygiene

After finishing any stage:

1. Check off completed items in [`STATUS.md`](../../STATUS.md).
2. Confirm `git status` contains no disposable temporary output and commit meaningful, self-contained updates per [`AGENTS.md`](../../AGENTS.md).
3. Report concrete verification evidence (counts, exit codes, gate outputs) and name the next stage along with any operator decision needed to proceed.
