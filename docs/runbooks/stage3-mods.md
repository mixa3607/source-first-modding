# Stage 3b Runbook — Runtime Mods & Profiles

Author, build, and verify live BepInEx Unity mods (`IL2CPP` or `Mono`) against the immutable baseline in `original/files/` using layered Windows NTFS profiles. The BepInEx build script selects the backend automatically from `game.scriptingBackend` in [`game.yaml`](../../game.yaml), and `./tools/sfm-tools.sh mods sync` packs stripped game + BepInEx reference assemblies into `mods/mixa3607--SfmMods/refs/` and writes `src/Build/Game.props`.

Component contracts live in [`mods/README.md`](../../mods/README.md), [`mods/mixa3607--SfmMods/README.md`](../../mods/mixa3607--SfmMods/README.md), [`profiles/README.md`](../../profiles/README.md), [`tools/dotnet/Sfm.Tools/docs/mods.md`](../../tools/dotnet/Sfm.Tools/docs/mods.md), and [`tools/dotnet/Sfm.Tools/docs/profile.md`](../../tools/dotnet/Sfm.Tools/docs/profile.md).

Stage 3b is independent of Hard-Lock #2 / Stage 3a and requires only Stage 1b outputs (`mods/BepInEx--BepInEx/output/payload`, `extracted/bepinex-libs/output`) and NTFS `profiles.localDir`. Stage 2 reconstructed C# (`extracted/polished-cs/`) is optional but strongly recommended for choosing reliable Harmony patch targets.

## 1. Verify prerequisites

- `./tools/doctor.sh` reports `[OK]` for WSL repo locality and Windows NTFS `profiles.localDir`.
- `mods/BepInEx--BepInEx/output/payload/` exists.
- `extracted/bepinex-libs/output/core/` exists (plus `output/interop/` when `game.scriptingBackend: il2cpp`).

## 2. Sync game references & author a BepInEx mod

First sync the stripped reference `.nupkg` and `src/Build/Game.props` from `game.yaml` (re-run whenever `original/files`, `bepinex-libs`, or `extracted/polished-cs/plans` changes):

```bash
./tools/sfm-tools.sh mods sync
```

Under `mods/mixa3607--SfmMods/src/`, copy the layout of `_Template/Sfm.Mods.TemplateMod` (e.g. `Mods.<ModName>/Sfm.Mods.<ModName>/`) — including its `.csproj` conventions (`IsBepInExTarget`, `Sfm.Mods.Shared` reference) and sibling `layer.yaml` (see [`mods/mixa3607--SfmMods/README.md`](../../mods/mixa3607--SfmMods/README.md)). `BepInEx.Plugin.targets` automatically wires the single `Sfm.GameRefs.*` reference package (`net6.0` + `SFM_IL2CPP` or `netstandard2.1` + `SFM_MONO` with publicized game members and `IgnoresAccessChecksTo`):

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

1. Create `profiles/<profile-name>/profile.yaml` starting from [`profiles/baseline/profile.yaml`](../../profiles/baseline/profile.yaml) (which already wires `/original/layer.yaml`, BepInEx, `Sfm.Mods.Shared`, `ConfigReloader`, and `RuntimeMcp`), and append your mod's `layer.yaml`.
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
4. While the game is running with `Sfm.Mods.RuntimeMcp` enabled, use the `unity-runtime` MCP bridge ([`config/mcp-bridge.yaml`](../../config/mcp-bridge.yaml)) to inspect live scene objects, read buffered logs, capture screenshots, and execute C# snippets directly in-game.
5. Confirm in `BepInEx/LogOutput.log` that `Chainloader startup complete` appears, the plugin loaded with `0` exceptions, and the Harmony patch or runtime feature actually fired in-game.

## 5. Stage 3b exit check

1. Check off **Stage 3b** in [`STATUS.md`](../../STATUS.md).
2. Commit mod sources, `layer.yaml`, `Sfm.Mods.slnx`, `profiles/<name>/profile.yaml`, and `STATUS.md` (keep disposable `bin/` and `obj/` out of Git).
3. Report the launch command (`./tools/sfm-tools.sh profile run profiles/<profile-name>`) and Windows NTFS executable path (`<WIN_RUN_DIR>\<exeName>.exe`).
