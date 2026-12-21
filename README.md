# SFM (Source-First Modding)

Source-First Modding (`SFM`) is a Windows + WSL2 workshop for recovering compiling, verified C# sources from compiled Unity games (`IL2CPP` and `Mono`), then building standalone Unity Editor projects and runtime mods from real sources instead of blind `DummyDll` stubs.

This repository is currently configured for the target declared in [`game.yaml`](game.yaml); live pipeline progress is tracked in [`STATUS.md`](STATUS.md).

> [!IMPORTANT]
> **Agent-operated workshop:** SFM is designed to be driven end-to-end by an AI coding agent (e.g. OpenCode, Antigravity, Claude Code) rather than executed manually step-by-step by a human. The repository provides structured contracts (`AGENTS.md`, `STATUS.md`, deterministic CLI gates, and MCP servers) so an orchestrator agent can run the heavy multi-stage recovery loop while the human stays in the loop for environment setup, stage locks, visual verification, and modding decisions.

Start by checking host prerequisites with `./tools/doctor.sh`, then hand [`docs/runbooks/README.md`](docs/runbooks/README.md) (along with [`docs/setup.md`](docs/setup.md) and [`docs/workflow.md`](docs/workflow.md)) to your coding agent.

## End-to-end demo

[![Original vs Rebuilt — 1:1 Frame-Locked Wipe](https://raw.githubusercontent.com/mixa3607/SFM-Demo-ChopChop/master/research/2026-12-11-demo-capture/output/original-vs-rebuilt-wipe.webp)](https://github.com/mixa3607/SFM-Demo-ChopChop)

*1:1 frame-locked wipe comparing the compiled IL2CPP build of **Chop Chop** (`Original`) against the SFM-recovered Unity rebuild (`Rebuilt`). Full showcase repository: [**mixa3607/SFM-Demo-ChopChop**](https://github.com/mixa3607/SFM-Demo-ChopChop).*

- **Full pipeline (`Unity 2020.3.17f1`, IL2CPP `v27.1`):** `363/363` runtime C# types recovered, `16/16` custom URP shaders rebuilt from DXBC, `15/15` scenes, `878/878` Addressables entries, playable `StandaloneWindows64` rebuild, plus two live BepInEx IL2CPP mods (code-only `ChefFu` + AssetBundle-backed `ChefsWardrobe`).
- **Verified against upstream source ([audit report](https://github.com/mixa3607/SFM-Demo-ChopChop/blob/master/research/2026-12-11-upstream-audit/README.md)):** `0` blockers (`P4`), `0` runtime logic defects across all `110` gameplay/`StateMachine` files, and `D0` math parity across all `16` shaders and `514` matched materials.
- **Cost & autonomy:** completed in ~1 day using **~4% of a $10/month OpenCode Go plan** (~$0.40 amortized on `deepseek-v4.1-flash`) plus a single cycle of **Google AI Pro ($20/month)**, at ~85–90% agent autonomy (~95%+ projected with the backported toolkit).

## High-level flow

```mermaid
flowchart LR
    original["original/files"] --> extract["1. Extract & Decompile"]
    extract --> source["2. Reconstruct & Polish (LLM + IL verify)"]
    source --> unity["3a. Standalone Unity Project"]
    source --> mods["3b. Mods & Profiles"]
    original --> mods
```

Runtime mods (BepInEx) can be built before every class is reconstructed, but the workshop is structured around recovering clean sources first and treating them as the foundation for both Unity project work and mods.

## Documentation

- [Setup & onboarding](docs/setup.md) — hard host requirements (Windows + WSL2, IDA Pro 9.5 for IL2CPP), game onboarding, `game.yaml` / `game.local.yaml`, and vendor tool setup.
- [Pipeline workflow & stage locks](docs/workflow.md) — stage boundaries, change propagation rules, and exit criteria.
- [Operator runbooks](docs/runbooks/README.md) — stage-by-stage execution playbooks, operator gates, and WSL ↔ Windows interop rules.
- [Tested stack & field notes](docs/tested-stack.md) — verified Unity line, RE tools, workhorse LLM models, and known boundaries.
- [Repository status](STATUS.md) — current stage checklist for the active game baseline.
- [All docs & dev conventions](docs/README.md) — `.NET` and `Deno` conventions, plus component links.

## Component entry points

- [`extracted/`](extracted/README.md) — extraction and source-materialization recipes.
- [`tools/doctor.sh`](tools/doctor.sh) — preflight check for WSL2/Windows prerequisites, IDA MCP, Unity Editor, and pinned vendor tools.
- [`tools/check.sh`](tools/check.sh) — unified code, test, static analysis (`jb`, Deno `audit`), script, and docs verification.
- [`tools/dotnet/`](tools/dotnet/README.md) — `.NET` CLIs ([`Sfm.Tools`](tools/dotnet/Sfm.Tools/README.md) and [`Sfm.AssetRipper`](tools/dotnet/Sfm.AssetRipper/README.md)).
- [`tools/deno/`](tools/deno/README.md) — `Deno` tools (`mcp-bridge`, `mcp-reconstruct`, `class-reconstruct`, `class-polish`, `docs-check`, `ida-db`).
- [`unity-project/`](unity-project/README.md) — standalone Unity project submodule pointer (`sources/`).
- [`mods/`](mods/README.md) & [`profiles/`](profiles/README.md) — mod recipes and layered Windows game profiles.
- [`AGENTS.md`](AGENTS.md) — repository structure, write boundaries, and contributor rules.

## License

This repository's own code, scripts, and documentation are licensed under the [Mozilla Public License 2.0](LICENSE) (`MPL-2.0`).

Third-party tools and mods referenced as submodules under `vendor/` and `mods/` retain their own upstream licenses. This repository does not include game files or proprietary third-party software (such as IDA Pro or Unity Editor).
