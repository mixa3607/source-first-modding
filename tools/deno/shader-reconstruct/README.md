# `shader-reconstruct`

Batch runner that reconstructs clean Unity ShaderLab/HLSL (including Built-in RP Surface Shaders) from extracted game
DXBC blobs via OpenCode and verifies every candidate against Unity's own `UnityShaderCompiler.exe` + headless Direct3D
11 WARP pixel/MRT/depth equivalence (`sfm-tools unity check-shader`).

## Contract

- Inputs: `unity-assets.sqlite` + `primary-content` shader dumps (`datasets.unityDatabase`),
  `vendor/3dmigoto/install/cmd_Decompiler.exe`, Unity Editor installation (`unityProject.unityExe` or
  `shaderReconstruct.unityDir`), and an OpenCode provider/model in `game.local.yaml`.
- Per-shader sandbox: each worker reads only its generated `context.md` and `candidate.shader` (pre-seeded with the
  deterministic ShaderLab scaffold), edits `candidate.shader`, and uses its dedicated MCP tools (`check_shader`,
  `inspect_compiled_variant` for on-demand 3Dmigoto diffing of its own compiled DXBC, `read_shader_include` for
  read-only access to Unity's built-in `CGIncludes` and RP package shader libraries, and `report_note` for logging notes
  to `notes.jsonl`).
- Verification gate: every contracted pass and keyword variant must compile cleanly via `UnityShaderCompiler.exe`, pass
  DXBC `VS -> PS` semantic linkage and VS+PS material binding liveness, and pass D3D11 WARP equivalence (`MAE < 1e-3`,
  `depthMae < 1e-3`, `0` NaN mismatches, `< 0.5%` discard mismatch) across all active render targets (`RT0..RT3`).
- Target selection: pass `shaderReconstruct.shaders` / `shaderReconstruct.namePrefixes`, or leave both empty to
  auto-discover every remaining `DummyShader` stub under `unityProject.localDir/Assets`. When a matching stale shader
  exists in `extracted/reconstructed-shaders/stale/` (after `sfm-tools unity migrate-shaders`), it is included in
  `context.md` as a reference.
- Optional apply & provenance export:
  - `shaderReconstruct.writeToOverrides=true` writes each passing `<slug>.shader` + `<slug>.json` sidecar (`shaderName`,
    `slug`, `guid`, `assetPath`, `sourceSha256`, `model`, `run`, `verifiedAt`) to `datasets.reconstructedShadersRoot`
    (`extracted/reconstructed-shaders/overrides/`) and clears matching `stale/` files.
  - `shaderReconstruct.writeToProject=true` overwrites passing `.shader` files in-place in `unityProject.localDir`
    (matched by `guid` → `assetPath` → `Shader "name"`) while preserving `.shader.meta` GUIDs.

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
