# Hard-Lock #2 Runbook — Unity Handoff

Freeze the static pipeline (Stages 0–2) and bootstrap a standalone Unity Editor repository on Windows NTFS (`unityProject.localDir`) with zero C# compile errors.

Component contracts live in [`tools/dotnet/Sfm.Tools/docs/unity.md`](../../tools/dotnet/Sfm.Tools/docs/unity.md#unity-bootstrap), [`vendor/unity-plugins/README.md`](../../vendor/unity-plugins/README.md), and [`unity-project/README.md`](../../unity-project/README.md).

> [!IMPORTANT]
> After Unity Handoff, Stages 0–2 are hard-locked for the Unity project. Do not regenerate `extracted/` expecting edits to flow back into Unity; ongoing Unity fixes live directly in the standalone Unity repository.

## 1. Confirm handoff decisions with the operator

Before tagging or bootstrapping, propose a concrete default based on repo layout and project size, and confirm three decisions:

1. **Freeze tag**: Confirm Stage 2 outputs (`reconstructed-cs`, `polished-cs`) are committed and agree on the annotated tag name (e.g. `unity-baseline-v<game.version>`).
2. **Unity repository topology**:
   - **Option A — Separate repository + pinned Git submodule** (`unity-project/sources` with `update = none` in `.gitmodules`; see [`unity-project/README.md`](../../unity-project/README.md)).
   - **Option B — Orphan branch in the current repository** (e.g. branch `unity-project` initialized in `unityProject.localDir` with the same `origin`, pushed only on explicit operator request).
3. **Git LFS toggle**: Enable Git LFS (`.gitattributes` from `unity-project/template/`) or plain Git if LFS quota is constrained.

Verify `unityProject.localDir` in `game.local.yaml` points to a Windows NTFS path (`/mnt/<drive>/...`, never WSL ext4) and `./tools/doctor.sh` detects the matching Unity Editor version plus Windows `git.exe` (and Windows `git-lfs` if LFS is enabled).

## 2. Create the freeze tag & initialize the NTFS Unity repo

1. Tag the clean Stage 2 commit in the main repository:
   ```bash
   git tag -a "unity-baseline-v<version>" -m "Freeze static pipeline for <Game> <version> Unity handoff"
   ```
2. Initialize the standalone Unity repo on NTFS using **Windows `git.exe`** via [`./tools/win-exe.sh`](wsl-windows-interop.md) (never WSL `git` across `/mnt/<drive>/...`):
   ```bash
   mkdir -p "<unityProject.localDir>"
   # Use -b main (or master) for Option A, or -b unity-project for Option B:
   ./tools/win-exe.sh git.exe -C "<WIN_UNITY_DIR>" init -b <branch>
   ./tools/win-exe.sh git.exe -C "<WIN_UNITY_DIR>" remote add origin "<remote-url>"
   # If Git LFS is enabled:
   ./tools/win-exe.sh git.exe -C "<WIN_UNITY_DIR>" lfs install --local
   ```

## 3. Classify third-party dependencies & configure bootstrap

Using `extracted/il2cpp-metadata/output/il2cpp.sqlite` and `DummyDll/` versions (on `il2cpp`) or `<DataDir>/Managed/*.dll` + `ScriptingAssemblies.json` (on `mono`), classify every non-engine assembly in `ExportedProject/Assets/Plugins/*.dll` into [`vendor/unity-plugins/plugins.yaml`](../../vendor/unity-plugins/plugins.yaml) and [`config/unity-project-bootstrap.yaml`](../../config/unity-project-bootstrap.yaml) (see [`tools/dotnet/Sfm.Tools/docs/unity.md`](../../tools/dotnet/Sfm.Tools/docs/unity.md#unity-bootstrap) and `config/unity-project-bootstrap.yaml` for exact schema keys):

> [!TIP]
> **Mono plugin advantage (`game.scriptingBackend: mono`):** AssetRipper exports real compiled Mono assemblies into `ExportedProject/Assets/Plugins/*.dll` (not empty IL2CPP stubs). Third-party DLLs that do not collide with UPM packages or Unity's BCL can stay in `Assets/Plugins/` directly without hunting down upstream sources; only rebind UPM packages, first-party `localAssemblies`, and strip BCL-colliding shims (such as `System.Runtime.CompilerServices.Unsafe.dll`).

- **Unity Registry & Git UPM packages (`packages` + `rebindPlugins`)**: pin exact versions or Git tags/commits matching the game's compiled API surface — check breaking changes (serialization formats, UGUI vs TMP migrations, renamed methods) against `extracted/decompiled-cs/output/{cpp2il,managed}/<ThirdPartyAsm>/`.
- **Precompiled binary DLLs (`externalPlugins`)**: pin sources in `vendor/unity-plugins/plugins.yaml`, run `./vendor/unity-plugins/fetch.sh`, and preserve `.dll.meta` GUIDs.
  - **Gotcha**: never list precompiled `.dll` filenames in `.asmdef` `references:` when `overrideReferences: false` — Unity auto-references them and rejects `.dll` names in `references:`.
- **Non-UPM open-source script packages (`localAssemblies` with `sourceDir`)**: pin by 40-char commit SHA in `vendor/unity-plugins/plugins.yaml`, exclude `Editor/` unless needed, preserve subdirectory layout and upstream `.asmdef` `versionDefines`, and rebind the matching stub DLL.
- **First-party game assemblies**: use `primaryAssembly: Assembly-CSharp` for single-assembly games, or `primaryAssembly: null` + `localAssemblies` for modular pure-`.asmdef` games.
- **Zero-ref & BCL-conflicting stubs (`removePlugins`)**: strip `__Generated.dll` and system shim stubs (e.g. `System.Runtime.CompilerServices.Unsafe.dll`) that collide with Unity's BCL.
- **Engine & asset flags**: configure package resource unpacking (e.g. TMP Essential Resources) and shader/compute remapping as applicable (`SerializeReference` v1 YAML and `URPProjectSettings.asset` are already emitted during Stage 1 export).

## 4. Run `unity bootstrap` & reach `0` compile errors

Run all four phases (`prepare` → `resolve-packages` → `rebind` → `verify-compile`):

```bash
./tools/sfm-tools.sh unity bootstrap
```

Verify in the JSON summary:
- `prepare.localRebinds`: `0` unresolved script references across local assemblies (set `allowUnresolved: true` on a `localAssemblies` entry only when stripped/deleted script refs in experimental scenes are confirmed).
- `rebind.report` / `rebind.relaxedReport`: `0` unresolved script references across UPM packages (use `allowUnresolved: true` only when stripped unused types are confirmed).
- `verifyCompile.errors`: **`0`**.
- **NTFS case-collision check**: Stage 1 `Sfm.AssetRipper` automatically disambiguates case-only filename collisions as `*__case<N>.<ext>`; check `extracted/unity-assets/output/asset-ripper.log` for any collision warnings under `Assets/Resources/` (since `Resources.Load` resolves by asset path).

Resolve any remaining first-compile issues before re-running `./tools/sfm-tools.sh unity bootstrap --phase verify-compile`:
- Third-party plugin version drift or game-specific helper methods added to vendored open-source libraries (verify exact signatures against `extracted/decompiled-cs/output/cpp2il/<Plugin>/`).
- Cross-assembly namespace collisions (`CS0104`) exposed by unstripped third-party DLLs — qualify ambiguous type names cleanly.
- Empty AssetRipper stubs left in `Assets/Plugins/Assembly-CSharp-firstpass/` — restore missing logic if referenced.

## 5. Configure `Tools/.env`, run baseline audit & shader verification

`unity bootstrap` passes `unityProject.unityExe` to `Tools/unity.sh` only for its own phases; for standalone `./Tools/unity.sh` invocations, create gitignored `Tools/.env` inside `unityProject.localDir` from `Tools/.env.example`:

```bash
printf 'UNITY_EXE="%s"\n' "$(./tools/sfm-tools.sh config get unityProject.unityExe)" > "<unityProject.localDir>/Tools/.env"
```

Then from `unityProject.localDir`:

```bash
./Tools/unity.sh audit
./Tools/unity.sh verify-shaders
```

Triage findings before committing the handoff baseline:
- **Missing scripts**: distinguish broken wiring in active scenes from platform-excluded scenes (e.g. mobile-only assemblies absent from Windows `original/files/` and logged as `Assembly '...' hasn't been found` in `extracted/unity-assets/output/asset-ripper.log`).
- **Dummy shaders**: count remaining stubs across all of `Assets/` (both `Assets/Shader/` and `Assets/Resources/`) via `grep -rl 'DummyShader' Assets/ | wc -l`. `verify-shaders` passes on empty AssetRipper dummy shaders — actual shader recovery happens in Stage 3a.
- **Asset warnings**: note dynamic `TMP_FontAsset` `MissingReferenceException` or material warnings in `Logs/audit-project.log` for Stage 3a.

## 6. Commit the handoff baseline

1. Measure tracked Unity project size (`Assets/`, `Packages/`, `ProjectSettings/`, `Tools/`) and commit the converged handoff baseline in the NTFS Unity repository via `./tools/win-exe.sh -t 300 git.exe` (override the 30s default timeout so large `add`/`commit`/LFS passes are not killed mid-operation), then anchor `sfm/upstream` and annotated tag `sfm/upstream-v<game.version>` on that commit (`git branch sfm/upstream HEAD && git tag -a "sfm/upstream-v<ver>" -m "sfm/upstream-v<ver>"`) for future game version upgrades via [`sfm-tools unity upgrade`](../../tools/dotnet/Sfm.Tools/docs/unity.md#unity-upgrade).
2. Update `unityProject.repo` / `unityProject.branch` (or pin `unity-project/sources` submodule commit) and check off **Hard-Lock #2** in [`STATUS.md`](../../STATUS.md).
3. Commit `config/unity-project-bootstrap.yaml`, `vendor/unity-plugins/plugins.yaml`, and `STATUS.md` in the main repository.
4. Proceed to [Stage 3a: Unity Recovery](stage3-unity-recovery.md) (and independently [Stage 3b: Runtime Mods](stage3-mods.md)).
