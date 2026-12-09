# SFM (Source-First Modding)

Source-First Modding (`SFM`) is a Windows + WSL2 workshop for recovering compiling, IL-verified C# sources from compiled Unity IL2CPP games, then building standalone Unity Editor projects and runtime mods from real sources instead of blind `DummyDll` stubs.

This repository is currently configured for the target declared in [`game.yaml`](game.yaml); live pipeline progress is tracked in [`STATUS.md`](STATUS.md).

## High-level flow

```mermaid
flowchart LR
    original["original/files"] --> extract["1. Extract & Decompile"]
    extract --> source["2. Reconstruct & Polish (LLM + IL verify)"]
    source --> lower["3. Lower to Unity C#"]
    lower --> unity["4a. Standalone Unity Project"]
    lower --> mods["4b. Mods & Profiles"]
    original --> mods
```

Runtime mods (BepInEx) can be built before every class is reconstructed, but the workshop is structured around recovering clean sources first and treating them as the foundation for both Unity project work and mods.

## Documentation

- [Setup & onboarding](docs/setup.md) — hard host requirements (Windows + WSL2, IDA Pro 9.5), game onboarding, `game.yaml` / `game.local.yaml`, and vendor tool setup.
- [Pipeline workflow & stage locks](docs/workflow.md) — stage boundaries, change propagation rules, and exit criteria.
- [Tested stack & field notes](docs/tested-stack.md) — verified Unity line, RE tools, workhorse LLM models, and known boundaries.
- [Repository status](STATUS.md) — current stage checklist for the active game baseline.
- [All docs & dev conventions](docs/README.md) — `.NET` and `Deno` conventions, plus component links.

## Component entry points

- [`extracted/`](extracted/README.md) — extraction and source-materialization recipes.
- [`tools/Sfm.Tools/`](tools/Sfm.Tools/README.md) — `.NET` CLI (`config`, `profile`, `reconstruct`, `polish`, `lower`, `unity`, `lfs`).
- [`tools/deno/`](tools/deno/README.md) — `Deno` tools (`mcp-bridge`, `mcp-reconstruct`, `class-reconstruct`, `class-polish`).
- [`unity-project/`](unity-project/README.md) — standalone Unity project submodule pointer (`sources/`).
- [`mods/`](mods/README.md) & [`profiles/`](profiles/README.md) — mod recipes and layered Windows game profiles.
- [`AGENTS.md`](AGENTS.md) — repository structure, write boundaries, and contributor rules.

## License

This repository's own code, scripts, and documentation are licensed under the [Mozilla Public License 2.0](LICENSE) (`MPL-2.0`).

Third-party tools and mods referenced as submodules under `vendor/` and `mods/` retain their own upstream licenses. This repository does not include game files or proprietary third-party software (such as IDA Pro or Unity Editor).
