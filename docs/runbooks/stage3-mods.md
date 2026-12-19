# Stage 3b Runbook — Runtime Mods & Profiles

Author, build, and verify live BepInEx Unity mods (`IL2CPP` or `Mono`) against the immutable baseline in `original/files/` using layered Windows NTFS profiles. BepInEx and UnityExplorer build scripts select the backend automatically from `game.scriptingBackend` in [`game.yaml`](../../game.yaml); `SfmMods` sets `ScriptingBackend` and `GameDataDir` explicitly in [`Directory.Build.props`](../../mods/mixa3607--SfmMods/src/Directory.Build.props).

Component contracts live in [`mods/README.md`](../../mods/README.md), [`mods/mixa3607--SfmMods/README.md`](../../mods/mixa3607--SfmMods/README.md), [`profiles/README.md`](../../profiles/README.md), and [`tools/dotnet/Sfm.Tools/docs/profile.md`](../../tools/dotnet/Sfm.Tools/docs/profile.md).

Stage 3b is independent of Hard-Lock #2 / Stage 3a and requires only Stage 1b outputs (`mods/BepInEx--BepInEx/output/payload`, `extracted/bepinex-libs/output`) and NTFS `profiles.localDir`. Stage 2 reconstructed C# (`extracted/polished-cs/`) is optional but strongly recommended for choosing reliable Harmony patch targets.

## 1. Verify prerequisites

- `./tools/doctor.sh` reports `[OK]` for WSL repo locality and Windows NTFS `profiles.localDir`.
- `mods/BepInEx--BepInEx/output/payload/` exists.
- `extracted/bepinex-libs/output/core/` exists (plus `output/interop/` when `game.scriptingBackend: il2cpp`).
- If the profile includes UnityExplorer (e.g. `profiles/baseline/profile.yaml`), build it once:
  ```bash
  ./mods/mixa3607--UnityExplorer/build.sh
  ```

## 2. Author a BepInEx mod

Under `mods/mixa3607--SfmMods/src/`, copy the layout of `_Template/Sfm.Mods.TemplateMod` (e.g. `Mods.<ModName>/Sfm.Mods.<ModName>/`) — including its `.csproj` conventions (`IsBepInExTarget`, `Sfm.Mods.Shared` reference) and sibling `layer.yaml` (see [`mods/mixa3607--SfmMods/README.md`](../../mods/mixa3607--SfmMods/README.md)). Set `ScriptingBackend` (`il2cpp` or `mono`) and `GameDataDir` in `Directory.Build.props` so `BepInEx.Plugin.targets` selects `net6.0` + `SFM_IL2CPP` (`BasePlugin`, `interop/`) or `netstandard2.1` + `SFM_MONO` (`BaseUnityPlugin`, `Managed/`):

1. Register the new project (and test project, if any) in `mods/mixa3607--SfmMods/src/Sfm.Mods.slnx`.
2. Respect `Directory.Build.props` gates (warnings as errors, XML docs on public types/members, nullable enabled, code style).
3. Use `Config.Bind(...)` and subscribe to `SettingChanged` so `Sfm.Mods.ConfigReloader` hot-reloads settings live.
4. Consult `extracted/polished-cs/` (or `extracted/decompiled-cs/`) to pick reliable Harmony targets (avoiding inlined methods on `il2cpp`).
5. If the mod needs custom Unity assets (AssetBundles), build the bundle in the matching-version Unity project (`unityProject.localDir` from Stage 3a) and include it under the mod's published `BepInEx/plugins/<AssemblyName>/` payload.

## 3. Build, test, and publish

From `mods/mixa3607--SfmMods/`:

```bash
dotnet build src/Sfm.Mods.slnx -c Release
dotnet test src/Sfm.Mods.slnx -c Release
dotnet publish src/Sfm.Mods.slnx -c Release
```

Confirm `0 Warning(s), 0 Error(s)` and published payloads under `bin/publish/BepInEx/plugins/<AssemblyName>/`.

## 4. Wire a layered profile & verify live on Windows NTFS

1. Create `profiles/<profile-name>/profile.yaml` starting from [`profiles/baseline/profile.yaml`](../../profiles/baseline/profile.yaml) (which already wires `/original/layer.yaml`, BepInEx, `UnityExplorer` with MCP enabled, `Sfm.Mods.Shared`, and `ConfigReloader`), and append your mod's `layer.yaml`.
2. Sync and launch on NTFS:
   ```bash
   ./tools/sfm-tools.sh profile run profiles/<profile-name>
   ```
3. Wait ~20–25s on first launch (BepInEx downloads Unity base libs and generates `interop/` once), then inspect status, `BepInEx/LogOutput.log`, and stop cleanly:
   ```bash
   ./tools/sfm-tools.sh profile status profiles/<profile-name>
   cat "<runDir>/BepInEx/LogOutput.log"
   ./tools/sfm-tools.sh profile stop profiles/<profile-name>
   ```
4. While the game is running with `UnityExplorer` enabled, you can use the `unity-explorer` MCP bridge ([`config/mcp-bridge.yaml`](../../config/mcp-bridge.yaml)) to inspect live scene objects, verify runtime state, and test mod behavior directly in-game.
5. Confirm in `BepInEx/LogOutput.log`:
   - `Chainloader startup complete`
   - Your plugin loaded with `0` exceptions
   - Your Harmony patch or runtime feature actually fired in-game (a clean build or sync alone is not proof of in-game behavior).

## 5. Stage 3b exit check

1. Check off **Stage 3b** in [`STATUS.md`](../../STATUS.md).
2. Commit mod sources, `layer.yaml`, `Sfm.Mods.slnx`, `profiles/<name>/profile.yaml`, and `STATUS.md` (keep disposable `bin/`, `obj/`, and `mods/mixa3607--UnityExplorer/output/` out of Git).
3. In the final handoff message, give the operator both the copy-paste launch command (`./tools/sfm-tools.sh profile run profiles/<profile-name>`) and the exact Windows NTFS path (`<WIN_RUN_DIR>\<exeName>.exe`) so they can play the modded game directly without hunting for the folder.
