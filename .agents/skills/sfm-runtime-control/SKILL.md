---
name: sfm-runtime-control
description: >-
  Control and inspect a running Windows Unity game profile via `sfm-tools profile`
  and `Sfm.Mods.RuntimeControl`. Use when launching or stopping a game profile,
  checking live Unity status/scenes, reading live BepInEx/Unity logs, capturing
  in-game screenshots, or executing C# snippets on Unity's main thread.
---

# SFM Runtime Control

Profiles with `Sfm.Mods.RuntimeControl` expose a per-instance loopback HTTP endpoint recorded in `<runDir>/BepInEx/cache/sfm-runtime-control.json` (random free port + auth token, so multiple profiles/games can run side by side).

## Commands

```bash
# Sync + launch (optional `-- <exe-args...>` replaces profile.yaml exeArgs wholesale; bare `--` launches with none), inspect status (+ live runtime & scenes), stop cleanly
./tools/sfm-tools.sh profile run    profiles/<name> [-- <exe-args...>]
./tools/sfm-tools.sh profile status profiles/<name> [--scenes]
./tools/sfm-tools.sh profile stop   profiles/<name>

# Buffered BepInEx/Unity logs (JSON by default; --raw for grep/tail)
./tools/sfm-tools.sh profile logs profiles/<name> --limit 100 --level warning --raw
./tools/sfm-tools.sh profile logs profiles/<name> --since-id <nextId>

# Capture in-game PNG screenshot (prints JSON with saved path; inspect via read_file)
./tools/sfm-tools.sh profile screenshot profiles/<name> -o /tmp/frame.png [--super-size 2]

# Compile via Roslyn and execute C# on Unity's main thread (-i - reads stdin by default)
./tools/sfm-tools.sh profile exec-cs profiles/<name> <<'EOF'
SceneManager.GetActiveScene().name
EOF

./tools/sfm-tools.sh profile exec-cs profiles/<name> -i /tmp/probe.cs
```

## Notes

- Always quote heredocs (`<<'EOF'`) so bash does not expand C# `$""` string interpolation.
- `exec-cs` accepts top-level statements, trailing expressions, helper/Harmony classes, or a class with `public static object? Run()`. Persist objects across calls with `RuntimeStash.Set(key, val)` / `RuntimeStash.Get<T>(key)` and log with `RuntimeStash.Log(msg)`.
- After `profile run`, wait for `profile status` to include a non-null `runtime` object (first BepInEx launch takes longer while initializing).
- Pipe JSON outputs directly into `jq` or `--raw` logs into `grep`/`tail` to keep large dumps out of context.
