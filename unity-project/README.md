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
- `Tools/unity.sh` — WSL-to-Windows batchmode wrapper (`compile`,
  `verify-shaders`, `audit`, `smoke-test`, `build`, `build-il2cpp`, `open`,
  `status`, `stop`).
- `Assets/Editor/SfmBuildTools.cs` — generic shader verification,
  project/scene audit, missing-script cleanup, unbaked `ReflectionProbe` build
  fix, Mono/IL2CPP player builds, and PlayMode scene smoke-test runner.

## Attaching a standalone Unity Git LFS repository (`sources/`)

Keep the Unity project on Windows NTFS rather than inside the WSL filesystem so
Unity Editor I/O and native Windows Git LFS operations stay fast.

1. Bootstrap and push the standalone Unity repository (configured with Git LFS),
   then record its remote URL under `unityProject.repo` in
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
`Tools/unity.sh` and Unity's `SFM/` menu.

## Advancing the pinned commit

To update `unity-project/sources` to a new milestone commit without checking out
the submodule on WSL:

```bash
git update-index --cacheinfo 160000,<full-40-char-sha>,unity-project/sources
```
