# Hard-Lock #2 Runbook — Unity Handoff

Freeze the static pipeline (Stages 0–2) and bootstrap a standalone Unity Editor repository on Windows NTFS (`unityProject.localDir`) with zero C# compile errors.

Component contracts live in [`tools/deno/unity-project-bootstrap/README.md`](../../tools/deno/unity-project-bootstrap/README.md), [`vendor/unity-plugins/README.md`](../../vendor/unity-plugins/README.md), and [`unity-project/README.md`](../../unity-project/README.md).

> [!IMPORTANT]
> After Unity Handoff, Stages 0–2 are hard-locked for the Unity project. Do not regenerate `extracted/` expecting edits to flow back into Unity; ongoing Unity fixes live directly in the standalone Unity repository.

## 1. Confirm handoff decisions with the operator

Before tagging or bootstrapping, confirm three decisions:

1. **Freeze tag**: Confirm Stage 2 outputs (`reconstructed-cs`, `polished-cs`, `lowered-cs`) are committed and agree on the annotated tag name (e.g. `unity-baseline-v<game.version>`).
2. **Unity repository topology**:
   - **Option A — Separate repository + pinned Git submodule** (`unity-project/sources` with `update = none` in `.gitmodules`; see [`unity-project/README.md`](../../unity-project/README.md)).
   - **Option B — Orphan branch in the current repository** (e.g. branch `unity-project` initialized in `unityProject.localDir` with the same `origin`, pushed only on explicit operator request).
3. **Git LFS toggle**: Enable Git LFS (`.gitattributes` from `unity-project/template/`) or plain Git if LFS quota is constrained.

Verify `unityProject.localDir` in `game.local.yaml` points to a Windows NTFS path (`/mnt/<drive>/...`, never WSL ext4) and `./tools/doctor.sh` detects the matching Unity Editor version.

## 2. Create the freeze tag & initialize the NTFS Unity repo

1. Tag the clean Stage 2 commit in the main repository:
   ```bash
   git tag -a "unity-baseline-v<version>" -m "Freeze static pipeline for <Game> <version> Unity handoff"
   ```
2. Initialize the standalone Unity repo on NTFS using **Windows `git.exe`** via [`./tools/win-exe.sh`](wsl-windows-interop.md) (never WSL `git` across `/mnt/<drive>/...`):
   ```bash
   mkdir -p "<unityProject.localDir>"
   ./tools/win-exe.sh git.exe -C "<WIN_UNITY_DIR>" init -b unity-project
   ./tools/win-exe.sh git.exe -C "<WIN_UNITY_DIR>" remote add origin "<remote-url>"
   # If Git LFS is enabled:
   ./tools/win-exe.sh git.exe -C "<WIN_UNITY_DIR>" lfs install --local
   ```

## 3. Classify third-party dependencies & configure bootstrap

Using `extracted/il2cpp-metadata/output/il2cpp.sqlite` and `DummyDll/` versions, classify every non-engine assembly in `ExportedProject/Assets/Plugins/*.dll` into [`vendor/unity-plugins/plugins.yaml`](../../vendor/unity-plugins/plugins.yaml) and [`config/unity-project-bootstrap.yaml`](../../config/unity-project-bootstrap.yaml):

- **Unity Registry & Git UPM packages (`packages:` + `rebindPlugins:`)**:
  - Pin exact versions or Git tags/commits (`#vX.Y.Z`) matching the game's compiled API surface — check breaking changes (serialization formats, UGUI vs TMP migrations, renamed methods) against `extracted/decompiled-cs/output/cpp2il/<ThirdPartyAsm>/`.
  - Add matching `rebindPlugins:` entries so script GUIDs rebind from AssetRipper stub DLLs to `Library/PackageCache`.
- **Precompiled binary DLLs (`externalPlugins:`)**:
  - Declare pinned sources (`files` or SHA-256-verified `.zip`/`.nupkg` `archives`) in `vendor/unity-plugins/plugins.yaml` and run `./vendor/unity-plugins/fetch.sh`.
  - Replace stub DLLs with `preserveMeta: true` to keep `.dll.meta` GUIDs intact.
  - **Gotcha**: Never list precompiled `.dll` filenames in `.asmdef` `references:` when `overrideReferences: false` — Unity auto-references them and rejects `.dll` names in `references:`.
- **Non-UPM open-source script packages (`localAssemblies:` with `sourceDir:`)**:
  - Pin repositories by 40-character commit SHA in `vendor/unity-plugins/plugins.yaml` (`git:`) and fetch with `./vendor/unity-plugins/fetch.sh`.
  - Exclude `Editor/` folders unless needed, preserve subdirectory layout so same-named files do not collide, preserve upstream `.asmdef` files (especially `versionDefines`), and set `stubDll: Assets/Plugins/<Assembly>.dll` so script GUIDs rebind cleanly.
- **First-party game assemblies**:
  - Single-assembly games: set `primaryAssembly: Assembly-CSharp`.
  - Modular pure-`.asmdef` games: set `primaryAssembly: null` and list each first-party assembly under `localAssemblies:` (defaults to `extracted/lowered-cs/output/<name>`).
- **Zero-ref & BCL-conflicting stubs (`removePlugins:`)**:
  - Remove `__Generated.dll` and system shim stubs (e.g. `System.Runtime.CompilerServices.Unsafe.dll`) that collide with Unity's BCL.
- **Package resources, shaders & engine flags**:
  - Configure `unpackPackageResources:` (e.g. `TMP Essential Resources.unitypackage`), `remapShaders: true`, `dedupDummyShaders: true` when AssetRipper duplicates shaders, `remapComputes: true` + `dummyComputeDirs: [Assets/ComputeShader]` when package ComputeShaders were exported as stubs, `fixSerializeRefV1: true` for Unity `2020.3`, and `urpMaterialVersion` for URP projects.

## 4. Run `unity-project-bootstrap` & reach `0` compile errors

Run all four phases (`prepare` → `resolve-packages` → `rebind` → `verify-compile`):

```bash
cd tools/deno/unity-project-bootstrap
deno task run
```

Verify in the JSON summary:
- `prepare.localRebinds`: `0` unresolved script references across local assemblies.
- `rebind.rebindPlugins`: `0` unresolved script references across UPM packages (use `allowUnresolved: true` only when stripped unused types are confirmed).
- `verifyCompile.errors`: **`0`**.

Common first-compile issues to resolve before re-running `--set unityProjectBootstrap.phase=verify-compile`:
- Third-party plugin version drift or game-specific helper methods added to vendored open-source libraries (verify exact signatures against `extracted/decompiled-cs/output/cpp2il/<Plugin>/`).
- Cross-assembly namespace collisions (`CS0104`) exposed by unstripped third-party DLLs — qualify ambiguous type names cleanly.
- Empty AssetRipper stubs left in `Assets/Plugins/Assembly-CSharp-firstpass/` — restore missing logic if referenced.

## 5. Run baseline audit & shader verification

From `unityProject.localDir`:

```bash
./Tools/unity.sh audit
./Tools/unity.sh verify-shaders
```

Triage findings before committing the handoff baseline:
- **Missing scripts**: distinguish broken wiring in active scenes from platform-excluded scenes (e.g. mobile-only assemblies absent from Windows `original/files/` and logged as `Assembly '...' hasn't been found` in `extracted/unity-assets/output/asset-ripper.log`).
- **Dummy shaders**: count remaining stubs via `grep -l 'DummyShader' Assets/Shader/*.shader | wc -l`. `verify-shaders` passes on empty AssetRipper dummy shaders — actual shader recovery happens in Stage 3a.
- **Asset warnings**: note dynamic `TMP_FontAsset` `MissingReferenceException` or material warnings in `Logs/audit-project.log` for Stage 3a.

## 6. Commit the handoff baseline

1. Measure tracked Unity project size (`Assets/`, `Packages/`, `ProjectSettings/`, `Tools/`) and obtain operator approval if `>50 MB`.
2. Commit the initial baseline in the NTFS Unity repository via `./tools/win-exe.sh git.exe`.
3. Update `unityProject.repo` / `unityProject.branch` (or pin `unity-project/sources` submodule commit) and check off **Hard-Lock #2** in [`STATUS.md`](../../STATUS.md).
4. Commit `config/unity-project-bootstrap.yaml`, `vendor/unity-plugins/plugins.yaml`, and `STATUS.md` in the main repository.
5. Proceed to [Stage 3a: Unity Recovery](stage3-unity-recovery.md) (and independently [Stage 3b: Runtime Mods](stage3-mods.md)).
