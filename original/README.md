# Baseline files

`files/` contains the immutable original game distribution declared in
[`game.yaml`](../game.yaml). When the baseline is hosted at a pinned external
release, an optional `original/fetch.sh` downloads, SHA-256-verifies, and unpacks it into
gitignored `files/`; otherwise `files/` is tracked directly in Git LFS (or kept local-only).
[layer.yaml](layer.yaml) defines the baseline game layer manifest for profiles.

`extra/` preserves third-party additions separately by source. Large or binary
additions are stored in Git LFS as `.tar` archives via
[`config/lfs.yaml`](../config/lfs.yaml) (`./tools/sfm-tools.sh lfs unpack`),
while their unpacked directories stay out of Git and baseline verification;
small plain-text layers (such as `steam/steam_appid.txt` + `layer.yaml`) may be
tracked directly in Git. Nothing in `extra/` may be merged into `files/`.

`manifest.json` records each file's relative path, size in bytes, and SHA-256.
Empty directories, modification times, and permissions are not recorded.

Initial generation for a new game baseline (requires Bash and Python 3.11+):

```bash
./original/init-manifest.sh
```

`init-manifest.sh` refuses to overwrite an existing `manifest.json` unless
`--force` is passed.

Verification (requires Bash and Python 3.11+):

```bash
./original/check.sh
```

Verification is read-only. Missing, additional, or modified files are errors.
Do not launch the game from `files/`: use a separate copy so the game or mod
loader cannot modify the baseline.

Verification does not update the manifest. Changing it means explicitly replacing
the project's baseline, not repairing a failed verification.
