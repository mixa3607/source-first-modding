# Tested Stack and Field Notes

> [!NOTE]
> This file records configurations verified in practice. It is a practical baseline, not a compatibility guarantee across other game versions, Unity majors, or LLM providers.

## Target game & engine

- **Distribution**: Windows Standalone Unity **IL2CPP** (`x64`: `GameAssembly.dll` + `global-metadata.dat`) or **Mono** (`x64` / `x86`: `MonoBleedingEdge/` or `Mono/` + `<DataDir>/Managed/*.dll`).
- **Unity lines**: **Unity `2020.3 LTS`** (`2020.3.17f1`, IL2CPP `v27.1`, C# 8.0) and **Unity `2022.3 LTS`** (`2022.3.62f2` IL2CPP `v31.1` and `2022.3.26f1` Mono, C# 9.0, `netstandard2.1`), with `Cpp2IL` recovery canary coverage through **Unity `6000.7`** (`v112`).
  - [`sfm-tools reconstruct decompile`](../tools/dotnet/Sfm.Tools/docs/reconstruct.md) and `reconstruct check` target `game.langVersion` declared in [`game.yaml`](../game.yaml) directly via embedded `ICSharpCode.Decompiler` and Roslyn.
  - Stages 0–2 (`extracted/`, `reconstruct`, `polish`) are mostly Unity-version-agnostic as long as `LibCpp2IL` (`Sfm.Il2Cpp`), `Kuna`, `Cpp2IL`, and `AssetRipper` support the metadata/asset version.

## Native RE and extraction tools

All extraction tools are pinned by commit or release checksum under `vendor/`:

- **Kuna (`mixa3607/kuna-il2cpp`)** ([`vendor/kuna`](../vendor/kuna/README.md)) + **[`Sfm.Il2Cpp`](../tools/dotnet/Sfm.Il2Cpp/README.md)** (`LibCpp2IL`): open-source headless IL2CPP metadata exporter, native hints generator (`kuna il2cpp hints`), and persistent NDJSON decompiler/facts daemon (`kuna serve`, used by `tools/deno/mcp-reconstruct`).
- **Cpp2IL recovery fork** ([`vendor/cpp2il`](../vendor/cpp2il/README.md)) with `--output-as dll_il_recovery` and `--native-hints`.
- **AssetRipper**, **3Dmigoto (`cmd_Decompiler`)**, **Unity Plugins fetcher**, and **OpenCode** (`vendor/opencode/`, pinned Linux x64 release).

## Workhorse LLM models and tuning

Batch reconstruction and polishing run through the vendored `OpenCode` CLI (`vendor/opencode/install/opencode`) using OpenAI-compatible provider entries in `game.local.yaml` (see [`game.local.example.yaml`](../game.local.example.yaml)):

- **`class-reconstruct` (heavy semantic recovery)**:
  - Verified primary workhorse: `deepseek-v4.1-flash` with **`high`** reasoning effort (`opencode-go/deepseek-v4.1-flash#high`; highest semantic fidelity across 30-class game and 21-class torture benchmarks).
  - Fast secondary option: `muse-ember-1.1` with **`high`** reasoning effort (`opencode-go/muse-ember-1.1-free#high`; ~2x faster wall time, slightly lower accuracy on the hardest classes).
  - Typical settings: dynamic `stepBudget` (`steps: null`), `timeoutMinutes: 45`, `concurrency: 8–12` (all workers share one persistent Kuna daemon).
  - Observed token volume on `deepseek-v4.1-flash#high`: `~250k–500k` combined tokens per class (mostly prompt-cache reads).
- **`class-polish` (local/parameter renames + cross-class XML docs)**:
  - Verified workhorse: `deepseek-v4.1-flash` with **`low`** reasoning effort (`opencode-go/deepseek-v4.1-flash#low`).
  - Typical settings: `steps: 14`, `timeoutMinutes: 15`, `concurrency: 8–24` with `verifyConcurrency: 4` to cap Roslyn peak memory independently of LLM parallelism.
  - Observed token volume on `deepseek-v4.1-flash#low`: `~25k–45k` tokens per file (~10x cheaper than reconstruction).

- **`shader-reconstruct` (DXBC → verified ShaderLab/HLSL)**:
  - Verified workhorse: `deepseek-v4.1-flash` with **`low`** reasoning effort (`opencode-go/deepseek-v4.1-flash#low`).
  - Typical settings: `steps: 40`, `timeoutMinutes: 15`, `concurrency: 4`.

Any OpenCode-compatible model with reliable tool calling and reasoning support can be declared in `game.local.yaml`; `reconstruct check`, `polish apply`, and `unity check-shader` act as deterministic gates regardless of the model used.

## Recurring Stage 2 reconstruction blind spots

Deterministic Stage 2 gates verify compilation at `game.langVersion`, type/attribute contracts, native facts, and IL-equivalent polishing — not full semantic equivalence of method bodies. Across real games, surviving defects concentrate in three patterns (targeted during Stage 3a Phase A audit):

- **Exception-handler semantics**: Cpp2IL strips native C++ `try`/`catch`/`finally` blocks, but `recovery-report.json` flags `NativeExceptionHandler` methods for `reconstruct triage` / `get_task_context`, and `get_native` appends PE `.pdata` MSVC FH4/FH3 catch funclets automatically. Still verify catch-all `finally` rethrow funclets are not misread as bare `catch {}`.
- **Subtle LLM body errors**: swapped same-typed struct fields, coalesced multi-field literal bit-offsets, unboxing boxed JSON integers as `(int)` instead of `(int)(long)`, or dropped property setters.
- **Duplicated inlined constructors**: IL2CPP constructor inlining duplicated alongside a `new` call.

## Recurring Unity & AssetRipper pitfalls

Field notes observed across recovered Unity projects (useful during Stage 3a bug hunting):

- **UPM `Resources/` shadowing**: `PackageCache/.../Resources/` prefabs can silently shadow identically named prefabs in `Assets/Resources/`. If a package shadows game resources, vendor the plugin into `Assets/` without its conflicting `Resources/` prefabs.
- **Instancing shader stripping**: `Sfm.AssetRipper`'s `GraphicsAndQualitySettingsModifier` preserves GPU instancing variants when shaders use `INSTANCING_ON`; if instanced meshes still fail to render in standalone builds, verify `GraphicsSettings.asset` `m_InstancingStripping` is `2` (Keep All).
- **Tight-trimmed standalone `Sprite` assets**: AssetRipper can export standalone 1:1 `Assets/Sprite/*.asset` files with tight-trimmed `m_Rect < Texture2D size` and `textureRectOffset == (0, 0)`, stretching `UI.Image` icons/logos. `sfm-tools unity rebind --remap-sprites` (enabled by default in `unity bootstrap`) remaps eligible 1:1 tight-trimmed sprites to native `Texture2D` `{fileID: 21300000, guid: <pngGuid>, type: 3}` while transforming `m_Border` and `m_Pivot` back into full-texture coordinates and leaving multi-sprite sheets and `SpriteAtlas` members untouched.
- **Duplicate-name and ext4-to-NTFS case-only filename collisions**: `Sfm.AssetRipper` disambiguates colliding asset paths into deterministic `<guid8>/` subdirectories (`<parent>/<guid8>/<Name>.<ext>`) during Stage 1 export; collisions inside `Assets/Resources/` (logged as warnings in `asset-ripper.log`) still require checking `Resources.Load` lookups by path.
- **Stale `Library/PlayerDataCache` after restoring missing GUIDs**: Unity's incremental player cache can skip re-serializing `data.unity3d` when newly restored `.asset` files resolve previously dangling GUIDs without touching scene files. Delete `Library/PlayerDataCache/<Target>` before rebuilding when restoring missing assets.
- **`Assets/Resources/` dummy shaders**: Shaders loaded via `Resources.Load` are exported under `Assets/Resources/` rather than `Assets/Shader/`. Check `grep -rl 'DummyShader' Assets/` (not only `Assets/Shader/`) before declaring shader recovery complete.
- **Texture compression on sensitive UI/LUT/SDF atlases**: `vendor/asset-ripper` patch `0008` preserves uncompressed and single-channel `Alpha8` `TextureImporter` settings; during Stage 3a audit, spot-check `.png.meta` `platformSettings` on cursors, LUTs, blue noise, and static `Alpha8` TMP SDF atlases if visual banding appears.

## Known boundaries and non-goals

- **No pure-Linux or pure-Windows host mode**: the supported environment is Windows + WSL2.
- **No Android / ARM64 `libil2cpp.so` support**: Windows standalone builds (`x64` `GameAssembly.dll` or `x64`/`x86` `MonoBleedingEdge/`/`Mono/`) are assumed throughout.
- **No reverse sync from Unity project to `extracted/`**: once Unity Handoff occurs, `extracted/` stays frozen (upstream game patch deltas move forward via `./tools/bump-baseline.sh` -> `sfm-tools unity upgrade`).
