# `shader-reconstruct`

OpenCode batch runner that reconstructs Unity ShaderLab/HLSL from extracted game DXBC blobs and gates every candidate
via [`sfm-tools unity check-shader`](../../dotnet/Sfm.Tools/docs/unity.md#unity-check-shader).

## Prerequisites

- Pinned [OpenCode](../../../vendor/opencode/README.md) (`./vendor/opencode/fetch.sh`) and provider credentials in
  `game.local.yaml`.
- Release build of [Sfm.Tools](../../dotnet/Sfm.Tools/README.md) (`./tools/sfm-tools.sh`), Windows `.NET 10` runtime
  (`dotnet.exe`), matching Unity Editor (`unityProject.unityExe` or `shaderReconstruct.unityDir`), and
  [3Dmigoto](../../../vendor/3dmigoto/README.md) (`./vendor/3dmigoto/fetch.sh`).
- Extracted [Unity assets](../../../extracted/unity-assets/README.md) (`datasets.unityDatabase`).

## Contract

- Uses standard `--tool shader-reconstruct` config layers ([`config.md`](../../dotnet/Sfm.Tools/docs/config.md),
  [`deno-conventions.md`](../../../docs/deno-conventions.md)) with defaults in [`appsettings.yaml`](appsettings.yaml).
- Per-shader sandbox: each worker reads/edits only its slot `candidate.shader` (seeded from deterministic ShaderLab
  metadata) + `context.md`, and calls its slot-scoped MCP server (check, compiled-DXBC inspection, read-only
  Unity/package `#include` lookup, and worker notes).
- Target selection: set `shaderReconstruct.shaders` / `shaderReconstruct.namePrefixes`, or leave both empty to
  auto-discover remaining `DummyShader` stubs under `unityProject.localDir/Assets`. Matching files under
  `extracted/reconstructed-shaders/stale/` are attached to `context.md` as delta references.
- Apply & export (only for verified passing shaders):
  - `shaderReconstruct.writeToOverrides=true`: writes `<slug>.shader` + `<slug>.json` to
    `datasets.reconstructedShadersRoot` (see
    [`extracted/reconstructed-shaders/README.md`](../../../extracted/reconstructed-shaders/README.md)) and clears
    matching `stale/` files.
  - `shaderReconstruct.writeToProject=true`: overwrites the target `.shader` in `unityProject.localDir` in-place while
    preserving `.shader.meta`.
- Exit codes: `0` when all targets pass, `1` on verification/infrastructure failure or abort, `2` on invalid arguments
  or config.

## Usage

```bash
cd tools/deno/shader-reconstruct

# Hard-Lock #2c: auto-discover all remaining DummyShader stubs, write overrides + Unity project
deno task run \
  --set 'shaderReconstruct.writeToOverrides=true' \
  --set 'shaderReconstruct.writeToProject=true'

# Targeted run on specific shaders without modifying project/overrides
deno task run \
  --set 'shaderReconstruct.shaders=["FX/Censor","Shader Graphs/MyFog"]' \
  --set 'shaderReconstruct.model=opencode-go/deepseek-v4.1-flash#low'
```

Verify tool changes with `./tools/check.sh deno`.
