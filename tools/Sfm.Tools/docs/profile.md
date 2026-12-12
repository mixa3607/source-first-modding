# `profile`

Sync, launch, inspect, and stop layered Windows game profiles under `profiles/`.

## Usage

```sh
./tools/sfm-tools.sh profile sync profiles/baseline [-o <path>]
./tools/sfm-tools.sh profile run profiles/baseline [-o <path>]
./tools/sfm-tools.sh profile status profiles/baseline [-o <path>]
./tools/sfm-tools.sh profile stop profiles/baseline [-o <path>]
```

Each subcommand writes a structured YAML result (`status`, `pid`, `runDir`, and `diff` for `sync`/`run`) to `stdout` by default, or to `--output` / `-o`. Relative profile paths resolve from the working directory. The runner finds the repository by walking upward from the profile path; profiles outside it are not supported.

When `profiles.localDir` is configured (required on Windows NTFS `/mnt/<drive>/...` in `game.local.yaml` because BepInEx/Doorstop fails to initialize from WSL UNC paths `\\wsl.localhost\...`), the run directory is `<profiles.localDir>/<repo-relative-profile-path>` and must lie outside the repository without symbolic links. When `profiles.localDir` is `null` or omitted, the runner falls back to `<profile>/.run`.

`profile run` syncs first, starts the Windows game, and returns immediately with its Windows PID without waiting for exit.

## Layers and operations

Each layer in `profile.yaml` either:

- Defines an optional repository-relative `root` (required when any operation uses `copy` or `hardlink`) and ordered `operations`, or
- References an external layer file with `from` (repository-relative path to a YAML file defining `name`, optional `root`, and `operations`).

A layer entry in `profile.yaml` may set `disabled: true` to skip applying it, and may set `name` alongside `from` to override the external layer's name; `from` cannot be combined with `root` or `operations`. External layer files are always loaded and validated, even when `disabled: true`.

Supported operation modes are `copy`, `hardlink`, and `bepinexConfigSet`. An operation's `path` is relative to the layer root (`copy`/`hardlink`) or `.run` (`bepinexConfigSet`). A leading `/` denotes that root, not the operating system root. Sync trees track files only; empty directories in source layers are not created.

- `copy` and `hardlink` recursively select files and cannot target `/BepInEx/config/`. Later file selections replace earlier selections for the same file; only the final selection is written.
- `bepinexConfigSet` targets only `.cfg` files under `/BepInEx/config/` and sets string values under `bepinexConfigSet: { Section: { Key: "value" } }`. Missing files are created minimally, missing sections/keys are appended, and existing unrelated settings and comments are preserved. Later `bepinexConfigSet` operations merge per section/key. Hardlinked `.cfg` targets in `.run` are rejected as conflicts.

## Sync and safety invariants

- Conflicting file/directory types are errors, except empty existing directories at a target file path, which are removed during apply. Non-empty existing directories blocking a target file are errors.
- Only missing or changed target entries are written. Extra files are preserved and logged.
- Copies are reused when size matches, modification time matches within one NTFS tick (100 ns), and the destination is not shared through hardlinks. Hardlinks are reused when device and inode match the selected source. Content is not hashed; same-size changes preserving the modification time within 100 ns are not detected.
- Use hardlinks for large read-only assets. Source and output must share a filesystem. Writing through a hardlink changes its source: use a copied replacement for modifications. Replacement unlinks the destination first.
- Symbolic links in source/output directories or target files are refused.
- Preparation checks for a game running from the selected profile using Windows PowerShell. Games running from other profiles do not block preparation. Run only one preparation per profile at a time and do not launch its game manually during preparation.
- There is no rollback after a failed preparation.
