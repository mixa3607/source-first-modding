# Reconstructed Shaders

Committed Unity ShaderLab/HLSL reconstructions (`overrides/<slug>.shader`) paired with per-shader binding and hash metadata (`overrides/<slug>.json`), applied onto the standalone Unity project by [`sfm-tools unity bootstrap`](../../tools/dotnet/Sfm.Tools/docs/unity.md#unity-bootstrap) during Hard-Lock #2.

> [!NOTE]
> Files under `overrides/` are produced by an LLM workflow ([`tools/deno/shader-reconstruct/`](../../tools/deno/shader-reconstruct/README.md)) verified against `UnityShaderCompiler.exe` + Direct3D 11 WARP and are **nondeterministic (unstable)** across re-runs. They are committed directly in Git so fresh clones and `sfm/upstream` rebuilds do not need to re-run LLM reconstruction.

## Contract

- Each entry in `overrides/` consists of two sibling files:
  - `<slug>.shader` — verified Unity `.shader` body.
  - `<slug>.json` — binding and provenance metadata:
    - `shaderName`, `slug`: Unity `Shader "..."` name and filesystem slug.
    - `guid`, `assetPath`: `.shader.meta` GUID and relative `Assets/...` path for in-place overlay (matched by `guid` → `assetPath` → `shaderName`, never modifying `.shader.meta`).
    - `sourceSha256`: deterministic SHA-256 of the shader's content fields (`m_ParsedForm` and compressed DXBC blobs) from `extracted/unity-assets/output/primary-content/`.
    - `model`, `run`, `verifiedAt`: provenance of the verification pass.
- `unity bootstrap` Phase 3 (`rebind`) validates every override's `sourceSha256` against the active `unity-assets.sqlite` before overlaying, failing fast if an override is stale after a game update.

## Migrating across a game version bump

After `./tools/bump-baseline.sh` and regenerating `extracted/unity-assets/`:

```bash
./tools/sfm-tools.sh unity migrate-shaders
```

Unchanged overrides stay in `overrides/` (refreshing `guid`/`assetPath` if moved); changed or removed overrides move into gitignored `stale/` so `unity bootstrap --clean` leaves them as `DummyShader` stubs on `sfm/upstream` for targeted re-reconstruction by `tools/deno/shader-reconstruct/`.
