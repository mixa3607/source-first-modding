# Unity Project

Standalone Unity project for the game declared in [`game.yaml`](../game.yaml),
bootstrapped into a dedicated Git LFS repository at Stage 3 (Unity Handoff)
after freezing the static reconstruction pipeline.

## Reusable starter files (`template/`)

`template/` holds game-agnostic starter files to copy into a newly bootstrapped
standalone Unity Git LFS repository:

- `.gitignore` and `.gitattributes` — Unity text normalization + Git LFS for
  heavy binaries and `.asset` files while keeping `ProjectSettings` and
  `ScriptableObject` assets diffable in plain Git.
- `Tools/unity.sh` and `Tools/.env.example` — WSL-to-Windows batchmode wrapper (`compile`,
  `verify-shaders`, `audit`, `repair-audio-mixers`, `fix-dynamic-fonts`, `smoke-test`,
  `build`, `build-il2cpp`, `open`, `status`, `stop`). Copy `Tools/.env.example` to gitignored
  `Tools/.env` and set `UNITY_EXE` (plus `BUILD_ARCH=x86` for 32-bit Windows `StandaloneWindows`
  games; defaults to `x64` / `StandaloneWindows64`) before running `./Tools/unity.sh` directly.
- `Assets/Editor/Sfm/` — conditional editor assemblies (`Sfm.Editor`, plus
  optional `Addressables/` and `TMP/` sub-assemblies) for shader verification,
  full-scene/material/clip audit, AudioMixer missing-plugin parameter audit/repair
  (`SfmAudioMixerAudit`), XR build-settings validation (`SfmXrAudit`),
  pre/post-build hooks (`SfmBuildHooks`, including `UnitySubsystems` sync),
  dynamic TMP font atlas repair, missing-script cleanup, unbaked
  `ReflectionProbe` build fix, Mono/IL2CPP player builds (with automatic
  Addressables content build when `com.unity.addressables` is present),
  Addressables/Localization manifest import, and PlayMode smoke-test runner.
  Isolated under `Sfm/` so its `.asmdef` never captures AssetRipper patches or
  custom editor scripts placed directly in `Assets/Editor/`.

## Attaching a standalone Unity Git LFS repository (`sources/`)

Keep the Unity project on Windows NTFS rather than inside the WSL filesystem so
Unity Editor I/O and native Windows Git LFS operations stay fast.

1. Bootstrap and push the standalone Unity repository (configured with Git LFS)
   using [`Sfm.Tools unity bootstrap`](../tools/dotnet/Sfm.Tools/docs/unity.md#unity-bootstrap)
   (and [`vendor/unity-plugins`](../vendor/unity-plugins/README.md) for any external
   non-UPM plugins), then record its remote URL under `unityProject.repo` in
   [`game.yaml`](../game.yaml) and your local Windows NTFS clone path under
   `unityProject.localDir` in gitignored `game.local.yaml` (see
   [`game.local.example.yaml`](../game.local.example.yaml)).
2. Pin its milestone commit as an uninitialized submodule pointer
   (`update = none` in [`.gitmodules`](../.gitmodules)):

```bash
git submodule add --name unity-project/sources <unity-repo-url> unity-project/sources
git config -f .gitmodules submodule.unity-project/sources.update none
```

## Working with the Unity project

Clone directly onto Windows NTFS using native Windows Git with Git LFS enabled:

```powershell
git lfs install
git clone <unity-repo-url> D:\Projects\MyGame-unity-project
```

All Editor commands (`compile`, `verify-shaders`, `audit`, `repair-audio-mixers`,
`smoke-test`, `build`, `build-il2cpp`, `open`) live inside that repository under
`Tools/unity.sh` (configure `UNITY_EXE` in gitignored `Tools/.env` from
`Tools/.env.example`) and Unity's `SFM/` menu.

## Advancing the pinned commit

To update `unity-project/sources` to a new milestone commit without checking out
the submodule on WSL:

```bash
git update-index --cacheinfo 160000,<full-40-char-sha>,unity-project/sources
```

## Organizing the Unity project (post-bootstrap guide)

AssetRipper exports non-Addressables assets into flat type folders (`Mesh/`, `Texture2D/`, `Material/`, etc.) and `Assembly-CSharp` into one flat folder. Optional domain reorganization happens directly in the standalone Unity repo without hardcoding domain heuristics into bootstrap tools.

### Hard invariants

- **Never move** runtime path-addressed or tooling-owned folders:
  `Assets/Resources/`, `Assets/StreamingAssets/`, `Assets/AddressableAssetsData/`,
  `Assets/Plugins/`, `Assets/Editor/`, and `Assets/TextMesh Pro/Shaders/`.
- **Always move `file` and `file.meta` together.** Unity tracks asset references by `.meta` GUID (including Addressables entries and `EditorBuildSettings`).
- Delete now-empty legacy folder `.meta` files; let `./Tools/unity.sh compile` generate `.meta` files for new folders.
- Do not change C# namespaces when moving `.cs` files into feature subfolders.
- **Git LFS `.gitattributes` for moved `ScriptableObject` assets**: `template/.gitattributes` routes generic `*.asset` files to Git LFS and overrides `Assets/MonoBehaviour/**/*.asset`, `Assets/Game/Data/**/*.asset`, and `Assets/Resources/**/*.asset` back to plain Git text. When moving plain-text YAML `ScriptableObject` `*.asset` files into other directories, add matching `!filter !diff !merge text eol=lf` rules in `.gitattributes` to keep them tracked as plain Git text (`sfm-tools unity upgrade` also smudges LFS-stored YAML `*.asset` files automatically during 3-way merges).

Verify moves with `./Tools/unity.sh compile`, `verify-shaders`, `audit`, and `smoke-test` before committing.
