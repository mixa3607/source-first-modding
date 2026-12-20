# Stage 3a Runbook — Unity Project Recovery & Bug Hunting

Turn the bootstrapped Unity project (`0` C# compile errors from Hard-Lock #2) into a visually faithful, shader-complete, launchable `StandaloneWindows64` rebuild.

All project edits happen directly inside `unityProject.localDir` on Windows NTFS and are committed via `./tools/win-exe.sh -t 300 git.exe -C "<WIN_UNITY_DIR>"` (see [WSL ↔ Windows Interop](wsl-windows-interop.md)). Unity commands live in `Tools/unity.sh` (requiring `Tools/.env` with `UNITY_EXE`, see [`unity-project/README.md`](../../unity-project/README.md)); CLI helpers live in [`tools/dotnet/Sfm.Tools/docs/unity.md`](../../tools/dotnet/Sfm.Tools/docs/unity.md).

For interactive scene/material inspection or screenshots, launch Unity Editor with `./Tools/unity.sh open` (enables the `unity-editor` MCP bridge configured in [`config/mcp-bridge.yaml`](../../config/mcp-bridge.yaml)). Batchmode commands (`compile`, `verify-shaders`, `audit`, `build`) require the GUI Editor to be stopped first (`./Tools/unity.sh status` / `./Tools/unity.sh stop`). **Never invoke `Unity.exe` inside parallel subagents** — Unity locks the project folder; run verification once in the coordinator.

## 1. Clean up ComputeShaders & third-party dummy shaders

1. If `Assets/ComputeShader/` still holds AssetRipper dummy compute `.asset` files (not already remapped during bootstrap), remap them to real package `.compute` files and remove the dummy folder:
   ```bash
   ./tools/sfm-tools.sh unity rebind \
     --project "<unityProject.localDir>" \
     --dummy-compute-dir "<unityProject.localDir>/Assets/ComputeShader"
   ```
2. Audit `Assets/` (both `Assets/Shader/` and `Assets/Resources/`) for `DummyShader` stubs and cross-check which `.shader.meta` GUIDs are still referenced across `.mat`, `.prefab`, `.unity`, `.asset`, and `.controller` files:
   - Delete zero-reference package/built-in dummy duplicates and their `.meta` files.
   - For open-source third-party shaders, replace only the `.shader` body from upstream while preserving its `.shader.meta` GUID.

## 2. Repair dynamic `TMP_FontAsset` atlases & presets

AssetRipper cannot export cleared 0x0 runtime dynamic TMP font atlases (`m_AtlasPopulationMode: 1`, `m_ClearDynamicDataOnBuild: 1`), leaving dangling `m_AtlasTextures` and secondary material preset `_MainTex` GUIDs.

Run the built-in Editor repair tool from `unityProject.localDir`:

```bash
./Tools/unity.sh fix-dynamic-fonts
./Tools/unity.sh audit
```

Confirm `MissingReferenceException` count for font atlases drops to `0`.

## 3. Decode Addressables & Localization (if present)

When the game uses `com.unity.addressables` (`original/files/<DataDir>/StreamingAssets/aa/catalog.json`):
1. Decode the catalog into the manifest path expected by `SfmAddressablesSetup.ApplyManifest` (matched against `<unityProject.localDir>/Assets` by `.meta` GUIDs preserved during Stage 1 export):
   ```bash
   ./tools/sfm-tools.sh unity decode-addressables \
     --catalog "original/files/<DataDir>/StreamingAssets/aa/catalog.json" \
     --project "<unityProject.localDir>" \
     --out-manifest "<unityProject.localDir>/Logs/sfm-addressables-manifest.json"
   ```
2. Apply the manifest via **SFM → Apply Addressables Manifest** in Unity Editor (or headless batchmode `-executeMethod SfmAddressablesSetup.ApplyManifest`) so Addressables groups and Localization tables build cleanly.

## 4. Extract & reconstruct custom shaders (operator delegation gate)

1. Install 3Dmigoto if not yet present:
   ```bash
   ./vendor/3dmigoto/fetch.sh
   ```
2. Extract and decompile custom shader DXBC subprograms (handles both Unity 2020.3 `m_SubPrograms` and Unity 2022.3 `m_PlayerSubPrograms` + DXBC trimming):
   ```bash
   ./tools/sfm-tools.sh unity extract-shaders \
     --unity-db extracted/unity-assets/output/unity-assets.sqlite \
     --primary-root extracted/unity-assets/output \
     --out-dir "<scratch-dir>/extracted-shaders" \
     --name-prefix "<Prefix1/>"
   ```
3. **Subagent delegation & quota gate**: For more than a handful of shaders, outsource disjoint shader families to parallel subagents instead of pulling all DXBC dumps into the coordinator's context — report the shader count and confirm with the operator first so a large fan-out does not unexpectedly burn quota:
   - Overwrite **only** the existing `.shader` file in-place (`Assets/Shader/` or `Assets/Resources/`) — **never** modify or delete `.shader.meta` files.
   - Match exact `Shader "..."` name, `Properties`, `Tags`, `GrabPass`, render state (`Cull`, `ZWrite`, `ZTest`, `Blend`, `BlendOp`, `ColorMask`, `Stencil`), `#pragma multi_compile*` keywords, GPU instancing buffers, and constant-buffer uniform bindings.
4. Verify in `unityProject.localDir`:
   ```bash
   grep -rl 'DummyShader' Assets/ | wc -l   # expect 0
   ./Tools/unity.sh verify-shaders          # expect errorShaders=0, totalErrors=0
   ```

## 5. Build & smoke-test `StandaloneWindows64`

1. Commit shader and asset recovery cleanly in the NTFS Unity repo.
2. Build the player (and run `./Tools/unity.sh smoke-test` if a PlayMode test is configured):
   ```bash
   ./Tools/unity.sh build
   ```
   Confirm `[SfmBuild] Result=Succeeded, Errors=0`.
3. Launch the built executable briefly (~10–15s) via `./tools/win-ps.sh` with `-logFile <winBuildDir>\player-smoke.log`, confirm the process stays alive with a window title, stop cleanly, and inspect `player-smoke.log`:
   - Confirm shader warmup completes with `0` shader/material errors.
   - Fix any startup exceptions directly in the Unity repo, commit, rebuild, and confirm `0` startup exceptions.

## 6. Two-phase bug hunting pass

Before declaring Stage 3a complete, run a two-phase bug hunting pass. Confirm with the operator before fanning out Phase A if the project is large enough to burn substantial subagent quota, and **always obtain separate confirmation before Phase B** because it launches live game executables on the desktop.

### Phase A — Static & Unity Editor audit (parallel read-only subagents)

Delegate three disjoint read-only audit domains to subagents so the coordinator's context stays clean:

1. **C#, OSS plugins & scene wiring**:
   - Inspect Stage 2 surgical fixes (`audit-verified/surgical-fix` in `extracted/reconstructed-cs/overrides/`), `notes.jsonl` workarounds, and the recurring Stage 2 blind spots + Unity/AssetRipper pitfalls in [`docs/tested-stack.md`](../tested-stack.md#recurring-stage-2-reconstruction-blind-spots).
   - Compare UPM and vendored third-party plugins against `extracted/decompiled-cs/output/{cpp2il,managed}/` for game-specific forks, schema drift, and `PackageCache` resource shadowing.
   - Audit `Awake`/`Start`/`OnEnable`/`OnDisable`/`OnDestroy` lifecycles for fresh-install `PlayerPrefs` nulls, destroyed Unity object checks through interfaces, and event subscription leaks (`+=` in `OnDestroy`).
2. **Shaders, materials, fonts & rendering**:
   - Check every `.mat` shader/texture GUID (including secondary TMP presets).
   - Cross-check all `Shader.Find` / `Shader.PropertyToID` calls against `GraphicsSettings.asset` and reconstructed `.shader` files (including instancing stripping per `tested-stack.md`).
   - Verify TMP settings, fallback font chains, sprite assets, and PostProcessing/URP profiles.
3. **`ProjectSettings`, `StreamingAssets`, `Resources` & asset importers**:
   - Verify SHA-256 parity of `Assets/StreamingAssets/` vs `original/files/<DataDir>/StreamingAssets/` (excluding `aa/` when Addressables are enabled).
   - Audit `ProjectSettings/*.asset`, `TagManager` sorting layers, `Resources.Load` targets (including any case-collision renames inside `Assets/Resources/` logged in `extracted/unity-assets/output/asset-ripper.log`), and dangling GUIDs in active scenes/prefabs.
   - Check AssetRipper `.png.meta` `platformSettings` for lossy compression on cursors, LUTs, blue noise, and static `Alpha8` TMP SDF atlases (see [`docs/tested-stack.md`](../tested-stack.md#recurring-unity--assetripper-pitfalls)).
   - Copy native x64 plugins / XR `UnitySubsystems/*/UnitySubsystemsManifest.json` + XR `boot.config` keys when present in `original/files/`.

Triage findings, apply confirmed fixes in the NTFS Unity repo, re-run `compile`, `verify-shaders`, and `build`, and commit.

### Phase B — Live visual & behavioral parity (separate operator approval)

Sync a clean vanilla NTFS profile (e.g. `profiles/vanilla/profile.yaml` referencing only `/original/layer.yaml`) via `./tools/sfm-tools.sh profile sync profiles/vanilla`, and launch the original game only from that NTFS run directory.

Run Original and Rebuilt **sequentially** (never simultaneously) at identical windowed resolution (`-screen-width 1280 -screen-height 720 -screen-fullscreen 0 -logFile <log>`):

1. Capture client-area PNG screenshots of the main screens and key modals on both builds (back up/restore shared `PlayerPrefs` layout keys if needed; confirm `0` leftover processes).
2. Compare screenshots visually and compute per-pixel diff heatmaps + MAE (see [`docs/tested-stack.md`](../tested-stack.md) for recurring AssetRipper UI sprite/rendering pitfalls).
3. Compare player logs for shader warmup parity and `0` runtime/shutdown exceptions.
4. Fix confirmed discrepancies, rebuild, re-verify visual and log parity, and commit.

## 7. Optional project organization & Stage 3a exit check

- Optionally organize flat AssetRipper folders by feature/domain following the hard invariants in [`unity-project/README.md`](../../unity-project/README.md#organizing-the-unity-project-post-bootstrap-guide).
- Advance the pinned submodule commit in `unity-project/sources` (if using Option A topology) and check off **Stage 3a** in [`STATUS.md`](../../STATUS.md).
