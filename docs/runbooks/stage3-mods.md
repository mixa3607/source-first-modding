# Stage 3b Runbook — Runtime Mods & Profiles

Author, build, and verify live BepInEx Unity IL2CPP mods against the immutable baseline in `original/files/` using layered Windows NTFS profiles.

Component contracts live in [`mods/README.md`](../../mods/README.md), [`mods/mixa3607--SfmMods/README.md`](../../mods/mixa3607--SfmMods/README.md), [`profiles/README.md`](../../profiles/README.md), and [`tools/Sfm.Tools/docs/profile.md`](../../tools/Sfm.Tools/docs/profile.md).

Stage 3b is independent of Hard-Lock #2 / Stage 3a and requires only Stage 1b outputs (`mods/BepInEx--BepInEx/output/payload`, `extracted/bepinex-libs/output`) and NTFS `profiles.localDir`. Stage 2 reconstructed C# (`extracted/lowered-cs/`) is optional but strongly recommended for choosing reliable Harmony patch targets.

## 1. Verify prerequisites

- `./tools/doctor.sh` reports `[OK]` for WSL repo locality and Windows NTFS `profiles.localDir`.
- `mods/BepInEx--BepInEx/output/payload/` exists.
- `extracted/bepinex-libs/output/{core,interop}/` exists.
- If the profile includes UnityExplorer (e.g. `profiles/baseline/profile.yaml`), build it once:
  ```bash
  ./mods/mixa3607--UnityExplorer/build.sh
  ```

## 2. Author a BepInEx IL2CPP mod

Under `mods/mixa3607--SfmMods/src/`, copy the layout of `_Template/Sfm.Mods.TemplateMod` (e.g. `Mods.<ModName>/Sfm.Mods.<ModName>/`):

1. **Project file (`.csproj`)**:
   - Keep `<TargetFramework>net6.0</TargetFramework>` and `<IsBepinExTarget>true</IsBepinExTarget>`.
   - Declare required BepInEx/Harmony DLLs in `<BepinExCoreReference Include="..." />`.
   - Declare game and Unity interop DLLs from `extracted/bepinex-libs/output/interop/` in `<BepinExInteropReference Include="..." />`.
   - Reference `../../Shared/Sfm.Mods.Shared/Sfm.Mods.Shared.csproj` with `<Private>false</Private>` when sharing helpers (AssetBundle/shader loading, logging, etc.).
2. **Code quality & runtime conventions**:
   - Respect `Directory.Build.props` gates (warnings as errors, XML docs on public types/members, nullable enabled, code style).
   - Use `Config.Bind(...)` and subscribe to `SettingChanged` so `Sfm.Mods.ConfigReloader` hot-reloads settings live.
   - Consult `extracted/lowered-cs/` (or `extracted/decompiled-cs/`) to pick non-inlined IL2CPP methods as Harmony targets.
3. **Layer manifest (`layer.yaml`)** next to the `.csproj`:
   ```yaml
   name: <mod-slug>
   root: /mods/mixa3607--SfmMods/src/Mods.<ModName>/Sfm.Mods.<ModName>/bin/publish
   operations:
     - mode: copy
       path: /
   ```
4. Register the new project (and test project, if any) in `mods/mixa3607--SfmMods/src/Sfm.Mods.slnx`.

## 3. Build, test, and publish

From `mods/mixa3607--SfmMods/`:

```bash
dotnet build src/Sfm.Mods.slnx -c Release
dotnet test src/Sfm.Mods.slnx -c Release
dotnet publish src/Sfm.Mods.slnx -c Release
```

Confirm `0 Warning(s), 0 Error(s)` and published payloads under `bin/publish/BepInEx/plugins/<AssemblyName>/`.

## 4. Wire a layered profile & verify live on Windows NTFS

1. Create `profiles/<profile-name>/profile.yaml` layering:
   - `/original/layer.yaml`
   - `/mods/BepInEx--BepInEx/layer.yaml` (plus `bepinexConfigSet` overrides for `BepInEx.cfg` as needed)
   - Optional `/mods/mixa3607--UnityExplorer/layer.yaml`
   - `/mods/mixa3607--SfmMods/src/Shared/Sfm.Mods.Shared/layer.yaml`
   - `/mods/mixa3607--SfmMods/src/Mods.ConfigReloader/Sfm.Mods.ConfigReloader/layer.yaml`
   - Your mod's `layer.yaml`
2. Sync and launch on NTFS (never launch inside `original/files/`):
   ```bash
   ./tools/sfm-tools.sh profile run profiles/<profile-name>
   ```
3. Wait ~20–25s on first launch (BepInEx downloads Unity base libs and generates `interop/` once), then inspect status, `BepInEx/LogOutput.log`, and stop cleanly:
   ```bash
   ./tools/sfm-tools.sh profile status profiles/<profile-name>
   cat "<runDir>/BepInEx/LogOutput.log"
   ./tools/sfm-tools.sh profile stop profiles/<profile-name>
   ```
4. Confirm in `BepInEx/LogOutput.log`:
   - `Chainloader startup complete`
   - Your plugin loaded with `0` exceptions
   - Your Harmony patch or runtime feature actually fired in-game (a clean build or sync alone is not proof of in-game behavior).

## 5. Stage 3b exit check

1. Check off **Stage 3b** in [`STATUS.md`](../../STATUS.md).
2. Commit mod sources, `layer.yaml`, `Sfm.Mods.slnx`, `profiles/<name>/profile.yaml`, and `STATUS.md` (keep disposable `bin/`, `obj/`, and `mods/mixa3607--UnityExplorer/output/` out of Git).
