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
  `verify-shaders`, `audit`, `fix-dynamic-fonts`, `smoke-test`, `build`,
  `build-il2cpp`, `open`, `status`, `stop`). Copy `Tools/.env.example` to gitignored
  `Tools/.env` and set `UNITY_EXE` (or export `UNITY_EXE`) before running `./Tools/unity.sh` directly.
- `Assets/Editor/Sfm/` — conditional editor assemblies (`Sfm.Editor`, plus
  optional `Addressables/` and `TMP/` sub-assemblies) for shader verification,
  full-scene/material/clip audit, dynamic TMP font atlas repair, missing-script
  cleanup, unbaked `ReflectionProbe` build fix, Mono/IL2CPP player builds (with
  automatic Addressables content build when `com.unity.addressables` is present),
  Addressables/Localization manifest import, and PlayMode smoke-test runner.
  Isolated under `Sfm/` so its `.asmdef` never captures AssetRipper patches or
  custom editor scripts placed directly in `Assets/Editor/`.

## Attaching a standalone Unity Git LFS repository (`sources/`)

Keep the Unity project on Windows NTFS rather than inside the WSL filesystem so
Unity Editor I/O and native Windows Git LFS operations stay fast.

1. Bootstrap and push the standalone Unity repository (configured with Git LFS)
   using [`tools/deno/unity-project-bootstrap`](../tools/deno/unity-project-bootstrap/README.md)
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

All Editor commands (`compile`, `verify-shaders`, `audit`, `smoke-test`,
`build`, `build-il2cpp`, `open`) live inside that repository under
`Tools/unity.sh` (configure `UNITY_EXE` in gitignored `Tools/.env` from
`Tools/.env.example`) and Unity's `SFM/` menu.

## Advancing the pinned commit

To update `unity-project/sources` to a new milestone commit without checking out
the submodule on WSL:

```bash
git update-index --cacheinfo 160000,<full-40-char-sha>,unity-project/sources
```

## Organizing the Unity project (post-bootstrap guide)

AssetRipper exports non-Addressables assets into flat type folders (`Mesh/`,
`Texture2D/`, `Material/`, `AnimationClip/`, `MonoBehaviour/`, `GameObject/`)
and `Assembly-CSharp` scripts into one flat folder. Reorganizing them by domain
makes the project practical as a modding SDK while remaining game-specific (do
not hardcode domain heuristics into generic bootstrap tools).

### Hard invariants

- **Never move** runtime path-addressed or tooling-owned folders:
  `Assets/Resources/`, `Assets/StreamingAssets/`, `Assets/AddressableAssetsData/`,
  `Assets/Plugins/`, `Assets/Editor/`, and `Assets/TextMesh Pro/Shaders/`.
- **Always move `file` and `file.meta` together.** Unity tracks asset references
  by `.meta` GUID (including Addressables entries and `EditorBuildSettings`), and
  Git LFS moves only small pointer files without re-uploading binaries.
- Delete now-empty legacy folder `.meta` files; let `./Tools/unity.sh compile`
  generate `.meta` files for newly created folders.
- Do not change C# namespaces when moving `.cs` files into feature subfolders.

### Recommended target layout

1. **Scripts by feature**: split flat `Assets/Scripts/Assembly-CSharp/*.cs` into
   subsystem folders (e.g. `Audio/`, `Characters/`, `Events/`, `Input/`,
   `Inventory/`, `Quests/`, `SaveSystem/`, `SceneManagement/`, `StateMachine/`,
   `UI/`).
2. **Root cleanup**: move `.playable` cutscenes (and track sub-assets) out of
   `MonoBehaviour/` into `Assets/Timelines/`, move `LocalizationSettings.asset`
   into `Assets/LocalizationFiles/`, move loose prefabs out of `GameObject/` into
   `Assets/Prefabs/`, and move `NavMeshData/` under `Assets/Scenes/NavMesh/`.
3. **Art by domain (optional)**: move raw AssetRipper art folders (`Mesh/`,
   `Texture2D/`, `Material/`, `AnimationClip/`, `Sprite/`, `AnimatorController/`,
   `Avatar/`, `Cubemap/`, `Font/`) under `Assets/Art/<Domain>/<Kind>/`
   (`Characters/`, `Environment/`, `Props/`, `UI/`, `VFX/`, `Shared/`) using
   prefab/material GUID references and naming patterns.

### Verification after moving assets

Run all four gates before committing:

```bash
./Tools/unity.sh compile
./Tools/unity.sh verify-shaders
./Tools/unity.sh audit
./Tools/unity.sh smoke-test
```
