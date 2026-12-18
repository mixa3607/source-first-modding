# Tested Stack and Field Notes

> [!NOTE]
> This file records configurations verified in practice. It is a practical baseline, not a compatibility guarantee across other game versions, Unity majors, or LLM providers.

## Target game & engine

- **Distribution**: Windows x64 Standalone Unity **IL2CPP** (`GameAssembly.dll` + `global-metadata.dat`) or **Mono** (`MonoBleedingEdge/` + `<DataDir>/Managed/*.dll`).
- **Unity lines**: **Unity `2020.3 LTS`** (`2020.3.17f1`, IL2CPP `v27.1`, C# 8.0) and **Unity `2022.3 LTS`** (`2022.3.62f2` IL2CPP `v31.1` and `2022.3.26f1` Mono, C# 9.0, `netstandard2.1`), with `Cpp2IL` recovery canary coverage through **Unity `6000.7`** (`v112`).
  - [`sfm-tools lower`](../tools/dotnet/Sfm.Tools/docs/lower.md) lowers modern C# syntax to the target `game.langVersion` declared in [`game.yaml`](../game.yaml).
  - Stages 0–2 (`extracted/`, `reconstruct`, `polish`) are mostly Unity-version-agnostic as long as `Il2CppDumper`, `Cpp2IL`, and `AssetRipper` support the metadata/asset version.

## Native RE and extraction tools

All extraction tools are pinned by commit or release checksum under `vendor/`:

- **IDA Pro `9.5`** with `ida-mcp` (used by `extracted/ida-db`, `extracted/cpp2il` hints export, and `tools/deno/mcp-reconstruct`).
- **Cpp2IL recovery fork** ([`vendor/cpp2il`](../vendor/cpp2il/README.md)) with `--output-as dll_il_recovery` and `--ida-hints`.
- **Il2CppDumper**, **ILSpy (`ilspycmd`)**, **AssetRipper**, **3Dmigoto (`cmd_Decompiler`)**, **Unity Plugins fetcher**, and **OpenCode** (`vendor/opencode/`, pinned Linux x64 release).

## Workhorse LLM models and tuning

Batch reconstruction and polishing run through the vendored `OpenCode` CLI (`vendor/opencode/install/opencode`) using OpenAI-compatible provider entries in `game.local.yaml` (see [`game.local.example.yaml`](../game.local.example.yaml)):

- **`class-reconstruct` (heavy semantic recovery)**:
  - Verified primary workhorse: `deepseek-v4.1-flash` with **`high`** reasoning effort (`opencode-go/deepseek-v4.1-flash#high`; highest semantic fidelity across 30-class game and 21-class torture benchmarks).
  - Fast secondary option: `muse-ember-1.1` with **`high`** reasoning effort (`opencode-go/muse-ember-1.1-free#high`; ~2x faster wall time, slightly lower accuracy on the hardest classes).
  - Typical settings: dynamic `stepBudget` (`steps: null`), `timeoutMinutes: 45`, `concurrency: 8–12` (all workers share one private IDA database copy).
  - Observed token volume on `deepseek-v4.1-flash#high`: `~250k–500k` combined tokens per class (mostly prompt-cache reads).
- **`class-polish` (local/parameter renames + cross-class XML docs)**:
  - Verified workhorse: `deepseek-v4.1-flash` with **`low`** reasoning effort (`opencode-go/deepseek-v4.1-flash#low`).
  - Typical settings: `steps: 14`, `timeoutMinutes: 15`, `concurrency: 8–24` with `verifyConcurrency: 4` to cap Roslyn peak memory independently of LLM parallelism.
  - Observed token volume on `deepseek-v4.1-flash#low`: `~25k–45k` tokens per file (~10x cheaper than reconstruction).

Any OpenCode-compatible model with reliable tool calling and reasoning support can be declared in `game.local.yaml`; `reconstruct check` and `polish apply` act as deterministic gates regardless of the model used.

## Recurring Stage 2 reconstruction blind spots

Deterministic Stage 2 gates verify compilation, type/attribute contracts, native facts, IL-equivalent polishing, and syntax lowering — not full semantic equivalence of method bodies. Across real games, surviving defects concentrate in three patterns (targeted during Stage 3a Phase A audit):

- **Exception-handler semantics**: Cpp2IL strips native C++ `try`/`catch`/`finally` blocks, but `recovery-report.json` flags `NativeExceptionHandler` methods for `reconstruct triage` / `get_task_context`, and `get_native` appends PE `.pdata` MSVC FH4/FH3 catch funclets automatically. Still verify catch-all `finally` rethrow funclets are not misread as bare `catch {}`.
- **Subtle LLM body errors**: swapped same-typed struct fields, coalesced multi-field literal bit-offsets, unboxing boxed JSON integers as `(int)` instead of `(int)(long)`, or dropped property setters.
- **Duplicated inlined constructors**: IL2CPP constructor inlining duplicated alongside a `new` call.

## Recurring Unity & AssetRipper pitfalls

Field notes observed across recovered Unity projects (useful during Stage 3a bug hunting):

- **UPM `Resources/` shadowing**: `PackageCache/.../Resources/` prefabs can silently shadow identically named prefabs in `Assets/Resources/`. If a package shadows game resources, vendor the plugin into `Assets/` without its conflicting `Resources/` prefabs.
- **Instancing shader stripping**: `GraphicsSettings.asset` `m_InstancingStripping` set to `0` (Strip Unused) can break shaders used only via dynamic `Graphics.DrawMeshInstanced` in standalone builds; set it to `2` (Keep All) if instanced meshes fail to render.
- **Tight-trimmed standalone `Sprite` assets**: AssetRipper can export standalone 1:1 `Assets/Sprite/*.asset` files with tight-trimmed `m_Rect < Texture2D size` and `textureRectOffset == (0, 0)`, stretching `UI.Image` icons/logos. When remapping references to native `Texture2D` `{fileID: 21300000, guid: <pngGuid>, type: 3}` (excluding multi-sprite sheets), transform `m_Border` and `m_Pivot` from tight-rect space back to full-texture space using `textureRectOffset` so 9-slice borders do not shrink.
- **ext4-to-NTFS case-only filename collisions**: AssetRipper running on WSL2 ext4 can emit case-colliding pairs (such as `Water.asset`/`water.asset` or `Rig.cs`/`rig.cs`). `Sfm.Tools unity bootstrap` automatically disambiguates colliding files as `*__case<N>.<ext>` while preserving `.meta` GUIDs (keeping `MonoBehaviour`/`ScriptableObject` component names intact), but collisions inside `Assets/Resources/` (flagged `inResources: true` in `prepare.caseCollisions`) still require checking `Resources.Load` lookups by path.
- **Stale `Library/PlayerDataCache` after restoring missing GUIDs**: Unity's incremental player cache can skip re-serializing `data.unity3d` when newly restored `.asset` files resolve previously dangling GUIDs without touching scene files. Delete `Library/PlayerDataCache/<Target>` before rebuilding when restoring missing assets.
- **`Assets/Resources/` dummy shaders**: Shaders loaded via `Resources.Load` are exported under `Assets/Resources/` rather than `Assets/Shader/`. Check `grep -rl 'DummyShader' Assets/` (not only `Assets/Shader/`) before declaring shader recovery complete.
- **Legacy `.png.meta` `textureFormat` on Unity 2022**: AssetRipper can emit legacy `TextureImporter` `textureFormat` fields without matching `platformSettings.format`, causing Unity 2022 to fall back to lossy `DXT5`/`BC7` on `Alpha8` TMP SDF atlases, blue noise, LUTs, and uncompressed UI palettes/cursors.

## Known boundaries and non-goals

- **No game-version bump workflow**: Stage 0 (`original/files/`) is permanently frozen for a given game version.
- **No non-IDA disassembler backend (IL2CPP)**: `ida-db`, `cpp2il --ida-hints`, and `mcp-reconstruct` require IDA Pro 9.5 + `ida-mcp` (not used when `game.scriptingBackend: mono`).
- **No pure-Linux or pure-Windows host mode**: the supported environment is Windows + WSL2.
- **No Android / ARM64 `libil2cpp.so` support**: Windows x64 standalone builds (`GameAssembly.dll` or `MonoBleedingEdge/`) are assumed throughout.
- **No reverse sync from Unity project to `extracted/`**: once Unity Handoff occurs, `extracted/` stays frozen.
