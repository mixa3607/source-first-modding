# Class Reconstruct CLI

Runs OpenCode reconstruction workers in parallel against recovered IL2CPP or Mono types and keeps the final artifacts.
The batch owns one [reconstruction MCP server](../mcp-reconstruct/README.md) (switched automatically by
`game.scriptingBackend`), so on `il2cpp` every worker shares one persistent Kuna daemon, on `mono` every worker shares
one indexed `Managed/` view, and the batch owner runs the authoritative `check()` after each worker finishes.

## Prerequisites

- Deno 2.9 or newer on `PATH`.
- Pinned [OpenCode](../../../vendor/opencode/README.md) binary installed via `./vendor/opencode/fetch.sh`.
- Extracted [decompiled C#](../../../extracted/decompiled-cs/README.md) dataset.
- On `il2cpp`: pinned [Kuna](../../../vendor/kuna/README.md) binary (`./vendor/kuna/fetch.sh`) and extracted
  [IL2CPP metadata](../../../extracted/il2cpp-metadata/README.md).
- On `mono`: `datasets.managedDir` pointing at `original/files/<dataDir>/Managed`.
- A Release build of [Sfm.Tools](../../dotnet/Sfm.Tools/README.md).
- Provider definitions and credentials under `opencode.providers` and `opencode.env` in gitignored `game.local.yaml`
  (see [`game.local.example.yaml`](../../../game.local.example.yaml)).

## Run

```sh
cd tools/deno/class-reconstruct
deno task run \
  --set 'classReconstruct.types=[Game.Scripts.Util.ExampleHelper, Game.Scripts.Base.InputManager]' \
  --set classReconstruct.concurrency=2
```

Uses the standard `--tool class-reconstruct` config layers ([`config.md`](../../dotnet/Sfm.Tools/docs/config.md),
[`deno-conventions.md`](../../../docs/deno-conventions.md)), with defaults in [`appsettings.yaml`](appsettings.yaml):

- Commit repeatable batch configs under `config/runs/class-reconstruct/` and run with `--config <path>`:
  ```yaml
  classReconstruct:
    assembly: Assembly-CSharp
    types:
      - Game.Scripts.Util.ExampleHelper
  ```
- Replace the configured type list with `--set 'classReconstruct.types=[Namespace.Type]'` or edit individual entries
  with `--set 'classReconstruct.types[0]=Namespace.Type'`.
- Or discover all decompiled types under the target assembly with `--set classReconstruct.all=true` (mutually exclusive
  with explicit `types`). Use dot-separated namespace/type prefixes in `includePrefixes` and `excludePrefixes` (e.g.
  `--set 'classReconstruct.includePrefixes=[GameCore]' --set 'classReconstruct.excludePrefixes=[GameCore.Generated]'`)
  to narrow either `all=true` discovery or an explicit `types` list; prefixes match on `.` boundaries and
  `excludePrefixes` applies after `includePrefixes`.
- By default (`steps: null`), each task's step budget scales with its decompiled file size via `stepBudget`
  (`clamp(min, ceil(base + sizeKiB * perKb), max)`); set `classReconstruct.steps=<N>` for a fixed override.
  `maxStalledChecks` (default `6`, `0` disables) aborts a task after consecutive non-improving `check_candidate` calls
  while preserving `Candidate.cs`, `check.json`, and `notes.jsonl`.
- Keep provider definitions and API keys in root `game.local.yaml` under `opencode.providers` and `opencode.env`.
- Leave `classReconstruct.agentDir: null` to auto-select `agents/reconstruct-il2cpp` on `il2cpp` and
  `agents/reconstruct-mono` on `mono`, or set an explicit directory path to override.

Exit codes: `0` when every task passes, `1` when the batch completed with check/infrastructure failures or was aborted,
and `2` on invalid arguments or startup validation failure (before creating output).

## What a run does

1. Validates model, reasoning variant, provider credentials, checker binary, OpenCode binary, and resolves all target
   types against the active backend metadata index (`il2cpp.sqlite` or `Managed/*.dll`) and decompiled C# reference
   tree.
2. Stages private slot workspaces (`work/slot-<N>/Candidate.cs`, plus read-only `PreviousOverride.cs` when a matching
   stale override exists under `extracted/reconstructed-cs/stale/<assembly>/`) separate from OpenCode's runtime
   directories, and starts the shared reconstruction MCP server and one shared `opencode serve` process.
3. Creates a new exclusive batch directory under `output` and runs `opencode run --server` workers across the slots with
   only the selected provider configured and per-slot MCP bearer credentials.
4. Copies `Candidate.cs`, writes redacted `stdout.jsonl` and `stderr.log`, and runs `check()` (skipped when the batch
   was aborted or the worker failed to start; still executed after a worker timeout).
5. Flushes `summary.json` atomically after each completed task (and on batch completion) without credentials, tokens, or
   `env`.

## Isolation

- Each slot's writable file is `slot-<N>/Candidate.cs`; OpenCode's `HOME`, `XDG_*`, and `TMPDIR` live in sibling runtime
  directories under `tempRoot` and are deleted after the batch.
- `Deno.Command` uses `clearEnv: true` with an explicit allowlist (private runtime dirs, `PATH`, locale, proxy/CA vars,
  selected provider credentials on the shared server only, and the per-run server password on clients).
- Agent permissions deny everything, then allow only that slot's `Candidate.cs` read/edit, optional read-only
  `PreviousOverride.cs` (delta reference from `stale/`), the read-only decompiled reference tree, and that slot's
  `reconstruct_<N>_*` tools.

Verify tool changes with `./tools/check.sh deno`.
