# Documentation

## Using SFM

- [Environment setup and game onboarding](setup.md) — hard host requirements, baseline setup, configuration layers, and vendor tool installation.
- [Pipeline workflow and stage locks](workflow.md) — Source-First Modding stages, propagation rules, lock boundaries, and exit criteria.
- [Tested stack and field notes](tested-stack.md) — verified Unity line, RE tools, workhorse LLM models, and known boundaries.

## Developing SFM

- [.NET conventions](dotnet-conventions.md) — accepted libraries, logging, and ReSharper static analysis rules.
- [Deno conventions](deno-conventions.md) — shared workspace, configuration loading, CLI contract, and logging rules.

Component-specific commands and contracts live beside their owners: [`extracted/`](../extracted/README.md), [`tools/Sfm.Tools/`](../tools/Sfm.Tools/README.md), [`tools/deno/`](../tools/deno/README.md), [`mods/`](../mods/README.md), [`profiles/`](../profiles/README.md), and [`unity-project/`](../unity-project/README.md).
