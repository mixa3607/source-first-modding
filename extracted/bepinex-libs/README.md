# BepInEx libraries

```bash
./extracted/bepinex-libs/extract.sh
```

Requires `jq`, NTFS `profiles.localDir`, the built [BepInEx payload](../../mods/BepInEx--BepInEx/README.md), and [Sfm.Tools](../../tools/dotnet/Sfm.Tools/README.md). Generating `interop/` (`il2cpp`) also requires network access on first run to download Unity base libraries unless cached.

- **Inputs**: `original/layer.yaml` + `mods/BepInEx--BepInEx/layer.yaml` in a temporary profile.
- **Output**: `output/core/` (plus `output/interop/` on `il2cpp`) and `output/LogOutput.log`.

Launches the game briefly on Windows NTFS, waits for BepInEx chainloader startup, stops the game, verifies backend assemblies, and removes the temporary profile (retaining `.extract.*/` on failure).

`output/` is gitignored and stored in Git LFS as `output.tar` via [`config/lfs.yaml`](../../config/lfs.yaml) (`./tools/sfm-tools.sh lfs unpack bepinex-libs` / `pack bepinex-libs`). Outputs are non-deterministic across runs.
