# `profile`

Sync, launch, inspect, control, and stop layered Windows game profiles under `profiles/`.

## Usage

```sh
./tools/sfm-tools.sh profile sync       profiles/baseline [-o <path>]
./tools/sfm-tools.sh profile run        profiles/baseline [-o <path>] [-- <exe-args...>]
./tools/sfm-tools.sh profile status     profiles/baseline [--scenes] [-o <path>]
./tools/sfm-tools.sh profile stop       profiles/baseline [-o <path>]
./tools/sfm-tools.sh profile logs       profiles/baseline [--limit N] [--level all|error|warning|info|debug] [--since-id ID] [--raw] [-o <path>]
./tools/sfm-tools.sh profile screenshot profiles/baseline [--super-size 1..4] [-o <png-path>]
./tools/sfm-tools.sh profile exec-cs    profiles/baseline [-i -|<script.cs>] [-o <path>]
```

Lifecycle subcommands (`sync`, `run`, `status`, `stop`) write a structured JSON result (`status`, `pid`, `runDir`, plus `diff` for `sync`/`run`, `exeArgs` for `run`, and `runtime` on `status` when `Sfm.Mods.RuntimeControl` responds) to `stdout` by default, or to `--output` / `-o`. Relative profile paths resolve from the working directory. The runner finds the repository by walking upward from the profile path; profiles outside it are not supported.

When `profiles.localDir` is configured (required on Windows NTFS `/mnt/<drive>/...` in `game.local.yaml` because BepInEx/Doorstop fails to initialize from WSL UNC paths `\\wsl.localhost\...`), the run directory is `<profiles.localDir>/<repo-relative-profile-path>` and must lie outside the repository without symbolic links. When `profiles.localDir` is `null` or omitted, the runner falls back to `<profile>/.run`.

`profile run` syncs first, starts the Windows game, and returns immediately with its Windows PID without waiting for exit. Optional default launch arguments can be declared at the root of `profile.yaml` via `exeArgs: ["-screen-width", "1280", ...]`. Passing `-- <exe-args...>` to `profile run` replaces `profile.yaml`'s `exeArgs` wholesale (pass a bare `--` to launch with no arguments).

## Live runtime control (`Sfm.Mods.RuntimeControl`)

When a profile includes `Sfm.Mods.RuntimeControl`, the plugin binds a loopback HTTP server (ephemeral port by default, `Port = 0`) and writes `<runDir>/BepInEx/cache/sfm-runtime-control.json` containing `{ pid, port, token, startedAtUtc, protocolVersion }`. Each profile run directory is isolated, so multiple profiles or games can run simultaneously without port collisions.

- `profile status <path> [--scenes]` — checks process PID and, when running, queries live status (active scene, loaded scenes, FPS, screen size, log counts, `RuntimeStash` keys; pass `--scenes` to include unloaded Build Settings scenes).
- `profile logs <path>` — fetches recent buffered BepInEx/Unity logs (`--limit`, `--level`, `--since-id`). Pass `--raw` for plain lines suitable for `grep`/`tail`.
- `profile screenshot <path>` — captures a PNG frame from the running game (`--super-size 1..4`), writes it to `-o <png-path>` (or `<runDir>/BepInEx/screenshots/screenshot-<timestamp>.png` by default), and prints `{ path, width, height, byteLength }` JSON to `stdout`.
- `profile exec-cs <path>` — reads C# from `-i -` (default, `stdin`) or `-i <script.cs>`, compiles it in memory via Roslyn against the target game's runtime assemblies (`il2cpp` interop + BepInEx CoreCLR, or `mono` Managed + BepInEx Mono, plus published `SfmMods` plugins), executes it on Unity's main thread, and returns `{ returnValue, returnType, durationMs, logs }` JSON. Scripts can share state across calls via `RuntimeStash.Set(key, value)` / `RuntimeStash.Get<T>(key)` and emit captured logs via `RuntimeStash.Log(msg)`.

## Layers and operations

Each layer in `profile.yaml` either:

- Defines an optional `root` (required when any operation uses `copy`) and ordered `operations` — `root` is repository-relative, or prefixed with `$unityProject` / `$unityProject/<subpath>` to resolve inside `unityProject.localDir` from `game.local.yaml` (e.g. `$unityProject/Builds/StandaloneWindows64`), or
- References an external layer file with `from` (repository-relative path to a YAML file defining `name`, optional `root`, and `operations`).

A layer entry in `profile.yaml` may set `disabled: true` to skip applying it, and may set `name` alongside `from` to override the external layer's name; `from` cannot be combined with `root` or `operations`. External layer files are always loaded and validated, even when `disabled: true`.

Supported operation modes are `copy` and `bepinexConfigSet`. An operation's `path` is relative to the layer root (`copy`) or `.run` (`bepinexConfigSet`). A leading `/` denotes that root, not the operating system root. Sync trees track files only; empty directories in source layers are not created.

- `copy` recursively selects files and cannot target `.cfg` files under `/BepInEx/config/` (non-`.cfg` files such as `.json` or `.yaml` may be copied there). Later file selections replace earlier selections for the same file; only the final selection is written.
- `bepinexConfigSet` targets only `.cfg` files under `/BepInEx/config/` and sets string values under `bepinexConfigSet: { Section: { Key: "value" } }`. Missing files are created minimally, missing sections/keys are appended, and existing unrelated settings and comments are preserved. Later `bepinexConfigSet` operations merge per section/key.

## Sync and safety invariants

- Conflicting file/directory types are errors, except empty existing directories at a target file path, which are removed during apply. Non-empty existing directories blocking a target file are errors.
- Only missing or changed target entries are written. Extra files are preserved and logged.
- Copies are reused when size matches and modification time matches within one NTFS tick (100 ns). Content is not hashed; same-size changes preserving the modification time within 100 ns are not detected. Replacement unlinks the destination before writing so an externally hardlinked target is never modified in place.
- Symbolic links in source/output directories or target files are refused.
- Preparation checks for a game running from the selected profile using Windows PowerShell. Games running from other profiles do not block preparation. Run only one preparation per profile at a time and do not launch its game manually during preparation.
- There is no rollback after a failed preparation.

## Exit codes

- `0` — command succeeded.
- `1` — refused because the game is already running (`AlreadyRunning` on `sync`/`run`), or C# compilation failed on `exec-cs` (diagnostics written to output and `stderr`).
- `2` — invalid arguments, missing manifest/config/endpoint, symlink/path violation, or runtime/process error.
