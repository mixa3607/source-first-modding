# BepInEx libraries

Run from the repository root in WSL:

```bash
./extracted/bepinex-libs/extract.sh
```

Requires Windows access from WSL to launch the game, the built
[BepInEx payload](../../mods/BepInEx--BepInEx/README.md), and the Release
build of [the profile runner](../../tools/Sfm.Tools/README.md). Generating
`interop/` also requires network access to download Unity base libraries for
the game's engine version unless cached by BepInEx.

Inputs: `original/layer.yaml` and `mods/BepInEx--BepInEx/layer.yaml` composed in
a temporary profile.
Output: `output/core/` and `output/interop/`, plus `output/LogOutput.log`.

The recipe verifies the baseline, syncs and launches the temporary profile,
waits for BepInEx chainloader startup to finish generating interop assemblies,
stops the game, verifies `BepInEx.Unity.IL2CPP.dll`, `UnityEngine.CoreModule.dll`,
and `Il2Cppmscorlib.dll`, publishes `output/`, and removes the temporary
profile. Failed runs stop the game and retain `.extract.*/` for diagnosis.

`output/` is excluded from Git and stored in Git LFS as `output.tar` via
[`config/lfs.yaml`](../../config/lfs.yaml) (`./tools/sfm-tools.sh lfs unpack bepinex-libs` to
restore, `pack bepinex-libs` after re-extracting). Generated assemblies and
`LogOutput.log` depend on the BepInEx build, extraction-time logs, and Unity
base libraries downloaded at extraction time, so hashes may vary between runs;
they are not verified for semantic completeness by the extractor.
