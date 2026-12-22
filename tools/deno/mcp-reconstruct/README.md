# Reconstruction MCP

Serves evidence and candidate checks for recovered IL2CPP or Mono assemblies through a unified `ReconstructionBackend`
selected by `game.scriptingBackend` (`il2cpp` or `mono`):

- **`il2cpp` backend**: uses one private copy of the [IDA database](../../../extracted/ida-db/README.md) and one session
  on a running IDA MCP server, running a fail-fast startup IDB integrity check (with one retry on a fresh copy),
  serializing IDA calls, and caching resolved results.
- **`mono` backend**: requires no IDA server; builds an ephemeral SQLite metadata/string index from
  `datasets.managedDir` (`original/files/<dataDir>/Managed/*.dll`) via `Sfm.Tools reconstruct mono-index`, disassembles
  CIL with obfuscator proxy resolution via `Sfm.Tools reconstruct mono-il`, and verifies candidates directly against the
  original Mono assembly.

The server takes no ownership of extracted data or candidate files.

## Run a batch

Prepare [decompiled C#](../../../extracted/decompiled-cs/README.md),
[Unity asset index](../../../extracted/unity-assets/README.md) (optional when set to `null`), and a Release build of
[Sfm.Tools](../../dotnet/Sfm.Tools/README.md). On `il2cpp`, also prepare
[recovered assemblies](../../../extracted/cpp2il/README.md) and
[IL2CPP metadata](../../../extracted/il2cpp-metadata/README.md); on `mono`, ensure `datasets.managedDir` points at
`Managed/`. Run from this directory with Deno and `rg` available:

```sh
deno task serve --config /path/to/batch.yaml
```

Example batch profile:

```yaml
mcpReconstruct:
  workspaceRoot: /path/to/workspaces
  tasks:
    - fullType: Game.Scripts.Util.ExampleHelper
      directory: helper
    - fullType: Game.Scripts.Base.InputManager
      directory: input
```

`workspaceRoot` and each `directory` must form a distinct real subdirectory containing `Candidate.cs`. The server checks
snapshots of the candidate and never edits it.

## Configuration

Uses the standard `--tool mcp-reconstruct` config layers ([`config.md`](../../dotnet/Sfm.Tools/docs/config.md),
[`deno-conventions.md`](../../../docs/deno-conventions.md)), with defaults in [`appsettings.yaml`](appsettings.yaml):

- Shared sections live in [`game.yaml`](../../../game.yaml) (`game.scriptingBackend`, `datasets.*`, and `mcp.idaPro.url`
  on `il2cpp`) and can be overridden machine-locally in `game.local.yaml`.
- Tool-specific settings live under `mcpReconstruct:` (`assembly`, optional `sourceRoot` override, `workRoot`,
  `workspaceRoot`, `tasks`, and optional binary-specific `hexraysHelpers` in `config/mcp-reconstruct.yaml`). When
  `mcpReconstruct.sourceRoot` is `null`, it defaults to `<datasets.decompiledRoot>/<mcpReconstruct.assembly>`.
- To change one task field in place, use `--set 'mcpReconstruct.tasks[0].fullType=Example.Type'`.

## Hex-Rays helpers (`mcpReconstruct.hexraysHelpers`)

On `il2cpp` startup, the server auto-detects binary-specific runtime helpers in Hex-Rays for pseudocode noise stripping
and GC write-barrier filtering (`metadataInit`, `nullReference`, `indexOutOfRange`, `gcWriteBarrierGlobals`). All fields
default to `null` / `[]` and usually need no manual configuration; explicit values in `config/mcp-reconstruct.yaml` (or
`--set`) override auto-detection, and startup logs to `stderr` report whether each field was auto-detected, matched,
missing, or disagreed.

## Protocol

The command prints one JSON line to `stdout` containing the loopback Streamable HTTP URL and per-task `Authorization`
headers; diagnostics go to `stderr`. Pass only the corresponding URL and header to each worker. The five tools are
`get_task_context`, `lookup`, `get_native`, `check_candidate`, and `report_note`.

`check_candidate` returns the full compact report and structured content without pagination. Missing evidence or
infrastructure failures are MCP tool errors. `nativeFactsPath` is populated on first check while the server runs.

Stop with `SIGINT` or `SIGTERM` to release IDA and remove the working copy. From TypeScript:

```ts
import { startReconstructionServer } from "../lib/reconstruct/server.ts";
import { loadConfig } from "./config.ts";

const config = await loadConfig(["/path/to/batch.yaml"]);
await using batch = await startReconstructionServer(config);
```

Verify tool changes with `./tools/check.sh deno`.
