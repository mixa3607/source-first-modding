# Stage 0 Runbook — Baseline & Vendor Setup

Establish the immutable **Hard-Lock #1** baseline (`original/files/`, `original/manifest.json`, `game.yaml`), configure machine-local NTFS paths and providers in `game.local.yaml`, and install pinned vendor tools.

Reference contract: [`docs/setup.md`](../setup.md) and [`original/README.md`](../../original/README.md).

## 1. Host pre-flight

Run `./tools/doctor.sh`.
- Stop and report any `[FAIL]` items caused by missing host software, along with concrete install/start instructions (e.g. starting Docker; Unity Editor install link comes from Step 3 once `game.unityVersion` is known).
- `[WARN]` items for `game.local.yaml`, `original/`, `vendor/*`, and matching Unity Editor (before `game.yaml` is customized) are expected at the start of Stage 0.
- `profiles.localDir` will report `[FAIL]` until `game.local.yaml` is created in Step 5.

## 2. Validate & acquire the game baseline into `original/files/`

Before copying multi-GB game trees into `original/files/`, perform a quick read-only check on the source directory:
- Confirm it is a Windows Unity build (`x64` or `x86` PE) and detect its scripting backend (`game.scriptingBackend`) and architecture (`game.architecture`):
  - **IL2CPP (`il2cpp`)**: `GameAssembly.dll` (x64 PE) and `<DataDir>/il2cpp_data/Metadata/global-metadata.dat` with unencrypted magic `AF 1B B1 FA`.
  - **Mono (`mono`)**: `MonoBleedingEdge/` or `Mono/` and `<DataDir>/Managed/*.dll` (no `GameAssembly.dll`); both `x64` and `x86` are supported.
  - Flag x86 IL2CPP builds, encrypted IL2CPP metadata, or kernel anti-cheat/DRM early.
- Confirm the source directory is clean and unmodded (no pre-existing `winhttp.dll`, `doorstop_config.ini`, `BepInEx/`, or `MelonLoader/`), and exclude downloader staging directories such as `.DepotDownloader/` before generating `original/manifest.json`. Always **copy** into `original/files/` — never move or symlink a live Steam/install directory.

Choose the storage strategy with the operator (proposing a default based on source and size):

### Mode A — Pinned external source (GitHub release / stable URL)
Prefer this when a version-pinned archive exists (avoids duplicating 100+ MB of game binaries in Git LFS):
1. Add `original/.gitignore` ignoring `/files/` and `/.fetch.*/`.
2. Write `original/fetch.sh` pinned to the exact release/URL, asset filename, and SHA-256 digest:
   - Use `gh release download` for private GitHub releases or `curl -fsSL` for public URLs.
   - Verify the archive with `sha256sum -c -`.
   - Extract `.zip` archives with Python `zipfile` (do not assume `unzip` is installed), unwrapping a single top-level directory if present.
   - Move atomically into `original/files/` and run `./check.sh` if `original/manifest.json` already exists.
3. Commit `original/fetch.sh`, `original/.gitignore`, and `original/manifest.json` (not `original/files/`).

### Mode B — Tracked in Git LFS
Use when no reproducible external source exists and the baseline fits your Git LFS budget:
1. Copy the untouched game directory into `original/files/`.
2. Track `original/files/**` in Git LFS (already configured in `.gitattributes`).

### Mode C — Local-only untracked baseline (commercial / Steam games)
Prefer this for local commercial/Steam builds that are too large for Git LFS quota or cannot be pushed to a remote:
1. Add `original/.gitignore` ignoring `/files/`.
2. Copy the untouched game directory into `original/files/`.
3. Commit `original/.gitignore` and `original/manifest.json` (not `original/files/`).

## 3. Inspect baseline and populate `game.yaml`

Perform a read-only inspection of `original/files/`:
1. Extract baseline metadata:
   - `game.scriptingBackend`: `il2cpp` or `mono`.
   - `game.architecture`: `x64` or `x86`.
   - `game.exeName`: executable stem (`<Name>.exe` without `.exe`).
   - `game.dataDir`: `<Name>_Data`.
   - `game.unityVersion`: exact Unity version of the build.
   - `game.langVersion`: C# language version supported by `game.unityVersion`.
   - On `mono`, set `datasets.managedDir: original/files/<dataDir>/Managed`, `datasets.gameAssembly: null`, `datasets.il2cppDatabase: null`, and `datasets.cpp2ilOutput: null`.
2. Inspect `<DataDir>/ScriptingAssemblies.json` early to see whether the game uses `Assembly-CSharp.dll` or modular `.asmdef` user assemblies (pure-`.asmdef` games have no `Assembly-CSharp.dll`).
3. Update [`game.yaml`](../../game.yaml) and verify resolution:
   ```bash
   ./tools/sfm-tools.sh config dump --no-local
   ```

## 4. Freeze and verify the manifest (Hard-Lock #1)

```bash
./original/init-manifest.sh
./original/check.sh
```

Confirm `./original/check.sh` exits `0`.

## 5. Interactive `game.local.yaml` setup

Do **not** leave `game.local.yaml` as a passive TODO — complete it immediately after `game.yaml` so NTFS `profiles.localDir` is ready before Stage 1b (`bepinex-libs`):

1. Propose concrete Windows NTFS defaults under `/mnt/<drive>/...` and confirm with the operator:
   - **`profiles.localDir`**: Windows NTFS path outside the repo (required before Stage 1b; BepInEx/Doorstop breaks on WSL UNC paths).
   - **`unityProject.localDir`**: Windows NTFS path (required at Hard-Lock #2).
   - **`unityProject.unityExe`**: explicit path to `Unity.exe` matching `game.unityVersion` (required at Stage 3).
   - **LLM provider(s) for `opencode`** (Stage 2): copy templates from [`game.local.example.yaml`](../../game.local.example.yaml) with placeholder API keys so secrets stay out of chat, or defer until Stage 2.
2. Confirm Unity Editor matching `game.unityVersion` is verified by `./tools/doctor.sh`. If missing, provide `unityhub://<unityVersion>/<changeset>` (using the 12-hex changeset from `UnityPlayer.dll`).

## 6. Install pinned vendor tools (sequentially)

Run the core Stage 1–2 `fetch.sh` scripts **sequentially** — several invoke `git submodule update`, which races on `.git/index.lock` if started in parallel:

```bash
# For game.scriptingBackend: il2cpp
for tool in opencode kuna cpp2il asset-ripper; do
    ./vendor/"$tool"/fetch.sh
done

# For game.scriptingBackend: mono (kuna and cpp2il are not required)
for tool in opencode asset-ripper; do
    ./vendor/"$tool"/fetch.sh
done
```

Optional Stage 3 helpers (`vendor/3dmigoto`, `vendor/unity-plugins`) can be fetched now or deferred until Hard-Lock #2 / Stage 3a.

## 7. Stage 0 exit check

1. Run `./tools/doctor.sh` and confirm `0 failed`, baseline OK, NTFS `profiles.localDir` OK, and all required `vendor/*` tools for `game.scriptingBackend` installed.
2. Check off Stage 0 in [`STATUS.md`](../../STATUS.md).
3. Commit `game.yaml`, `STATUS.md`, and `original/` (`manifest.json`, plus `fetch.sh`/`.gitignore` for Mode A, `files/` for Mode B, or `.gitignore` for Mode C).
4. Proceed to [Stage 1: Static Extraction](stage1-extraction.md).
