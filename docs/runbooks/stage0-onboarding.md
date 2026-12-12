# Stage 0 Runbook — Baseline & Vendor Setup

Establish the immutable **Hard-Lock #1** baseline (`original/files/`, `original/manifest.json`, `game.yaml`), configure machine-local NTFS paths and providers in `game.local.yaml`, and install pinned vendor tools.

Reference contract: [`docs/setup.md`](../setup.md) and [`original/README.md`](../../original/README.md).

## 1. Host pre-flight

Run `./tools/doctor.sh`.
- Stop and report any `[FAIL]` items caused by missing host software (installing host software requires operator approval).
- `[WARN]` items for `game.local.yaml`, `original/`, `vendor/*`, and matching Unity Editor (before `game.yaml` is customized) are expected at the start of Stage 0.
- `profiles.localDir` will report `[FAIL]` until `game.local.yaml` is created in Step 5.

## 2. Acquire the game baseline into `original/files/`

Choose the storage strategy with the operator based on source reproducibility:

### Mode A — Pinned external source (GitHub release / stable URL)
Prefer this when a version-pinned archive exists (avoids duplicating 100+ MB of game binaries in Git LFS):
1. Add `original/.gitignore` ignoring `/files/` and `/.fetch.*/`.
2. Write `original/fetch.sh` pinned to the exact release/URL, asset filename, and SHA-256 digest:
   - Use `gh release download` for private GitHub releases or `curl -fsSL` for public URLs.
   - Verify the archive with `sha256sum -c -`.
   - Extract `.zip` archives with Python `zipfile` (do not assume `unzip` is installed), rejecting path traversal (`..` / absolute paths) and unwrapping a single top-level directory if present.
   - Move atomically into `original/files/` and run `./check.sh` if `original/manifest.json` already exists.
3. Commit `original/fetch.sh`, `original/.gitignore`, and `original/manifest.json` (not `original/files/`).

### Mode B — Local directory or archive
Use when no reproducible external source exists:
1. Copy the untouched game directory into `original/files/`.
2. Track `original/files/**` in Git LFS (already configured in `.gitattributes`). Obtain explicit operator approval before committing if the total exceeds 50 MB.

Never launch the game inside `original/files/` or edit files inside it.

## 3. Inspect baseline and populate `game.yaml`

Perform a read-only inspection of `original/files/`:
1. Confirm `GameAssembly.dll` and `<DataDir>/il2cpp_data/Metadata/global-metadata.dat` exist (verifying a Windows x64 IL2CPP build).
2. Extract baseline metadata:
   - `game.exeName`: executable stem (`<Name>.exe` without `.exe`).
   - `game.dataDir`: `<Name>_Data`.
   - `game.unityVersion`: exact Unity version string matching `20\d\d\.\d+\.\d+[abfp]\d+` inside `<DataDir>/globalgamemanagers`.
   - `game.langVersion`: `"8.0"` for Unity `2020.3`, `"9.0"` for Unity `2022.3`.
3. Inspect `<DataDir>/ScriptingAssemblies.json` early to see whether the game uses `Assembly-CSharp.dll` or modular `.asmdef` user assemblies (pure-`.asmdef` games have no `Assembly-CSharp.dll`).
4. Update [`game.yaml`](../../game.yaml) and verify resolution:
   ```bash
   ./tools/sfm-tools.sh config dump --no-local
   ```

## 4. Freeze and verify the manifest (Hard-Lock #1)

```bash
./original/init-manifest.sh
./original/check.sh
```

Confirm `./original/check.sh` exits `0`. Never use `--force` to repair a failing baseline check after onboarding.

## 5. Interactive `game.local.yaml` setup

Do **not** leave `game.local.yaml` as a passive TODO — complete it immediately after `game.yaml` so NTFS `profiles.localDir` is ready before Stage 1b (`bepinex-libs`):

1. Inspect mounted Windows NTFS drives (`df -h /mnt/[a-z]`) and derive a clean slug (e.g. `<owner>--<repo>` from `git remote get-url origin`) to propose concrete defaults such as `/mnt/<drive>/SFM/<slug>/profiles` and `/mnt/<drive>/SFM/<slug>/unity-project`.
2. Ask the operator for:
   - **`profiles.localDir`**: Windows NTFS path (`/mnt/<drive>/...`, outside the repo). Mandatory before Stage 1b (`bepinex-libs`) because BepInEx/Doorstop silently fails when launched from WSL UNC paths (`\\wsl.localhost\...`).
   - **`unityProject.localDir`**: Windows NTFS path (`/mnt/<drive>/...`, required at Hard-Lock #2).
   - **LLM provider(s) for `opencode`** (Stage 2): copy templates from [`game.local.example.yaml`](../../game.local.example.yaml) or defer until Stage 2.
   - **Secret handling**: write gitignored `game.local.yaml` with `sk-replace-me` placeholders so the operator pastes API keys directly into the file rather than into chat.
3. Confirm Unity Editor matching `game.unityVersion` is detected by `./tools/doctor.sh` (or note `UNITY_EXE` if installed outside standard Unity Hub paths).

## 6. Install pinned vendor tools (sequentially)

Run the five core Stage 1–2 `fetch.sh` scripts **sequentially** — four of them invoke `git submodule update`, which races on `.git/index.lock` if started in parallel:

```bash
for tool in opencode il2cpp-dumper cpp2il ilspy asset-ripper; do
    ./vendor/"$tool"/fetch.sh
done
```

Optional Stage 3 helpers (`vendor/3dmigoto`, `vendor/unity-plugins`) can be fetched now or deferred until Hard-Lock #2 / Stage 3a.

## 7. Stage 0 exit check

1. Run `./tools/doctor.sh` and confirm `0 failed`, baseline OK, NTFS `profiles.localDir` OK, and all five core `vendor/*` tools installed.
2. Check off Stage 0 in [`STATUS.md`](../../STATUS.md).
3. Commit `game.yaml`, `original/` metadata (`manifest.json`, and `fetch.sh`/`.gitignore` if Mode A), and `STATUS.md`.
4. Proceed to [Stage 1: Static Extraction](stage1-extraction.md).
