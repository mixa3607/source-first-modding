# Reconstruction MCP

Serves evidence and candidate checks for recovered IL2CPP or Mono assemblies through a unified `ReconstructionBackend`
selected by `game.scriptingBackend` (`il2cpp` or `mono`):

- **`il2cpp` backend**: uses one private copy of the [IDA database](../../../extracted/ida-db/README.md) and one session
  on a running IDA MCP server, serializing IDA calls and caching resolved results.
- **`mono` backend**: requires no IDA server; builds an ephemeral SQLite metadata/string index from
  `datasets.managedDir` (`original/files/<dataDir>/Managed/*.dll`) via `Sfm.Tools reconstruct mono-index`, disassembles
  CIL with obfuscator proxy resolution via `Sfm.Tools reconstruct mono-il`, and verifies candidates directly against the
  original Mono assembly.

The server takes no ownership of extracted data or candidate files.

## Run a batch

Prepare [decompiled C#](../../../extracted/decompiled-cs/README.md),
[Unity asset index](../../../extracted/unity-assets/README.md) (optional when set to `null`), and a Release build of
[Sfm.Tools](../../Sfm.Tools/README.md). On `il2cpp`, also prepare
[recovered assemblies](../../../extracted/cpp2il/README.md) and
[IL2CPP metadata](../../../extracted/il2cpp-metadata/README.md); on `mono`, ensure `datasets.managedDir` (or
`game.dataDir`) points at `Managed/`. Run from this directory with Deno and `rg` available:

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

Configuration is loaded via `Sfm.Tools config dump --tool mcp-reconstruct --format json` (merging
[`appsettings.yaml`](appsettings.yaml), [`game.yaml`](../../../game.yaml), `config/mcp-reconstruct.yaml`,
`game.local.yaml`, and `config/mcp-reconstruct.local.yaml`), followed by repeatable `--config <path>` and
`--set <path=value>` overrides:

- Shared sections live in [`game.yaml`](../../../game.yaml) (`game.scriptingBackend`, `datasets.*`, and `mcp.idaPro.url`
  on `il2cpp`) and can be overridden machine-locally in `game.local.yaml`.
- Tool-specific settings live under `mcpReconstruct:` (`assembly`, optional `checkerDll` and `sourceRoot` overrides,
  `workRoot`, `workspaceRoot`, `tasks`, and optional binary-specific `hexraysHelpers` for `metadataInit`,
  `nullReference`, `indexOutOfRange`, and `gcWriteBarrierGlobals` in `config/mcp-reconstruct.yaml`). When
  `mcpReconstruct.sourceRoot` is `null`, it defaults to `<datasets.decompiledRoot>/<mcpReconstruct.assembly>`.
- Relative paths in repository layers resolve from the repository root; relative paths in `--config` files resolve from
  that file's directory; relative paths in `--set` resolve from `Deno.cwd()`.
- To change one task field in place, use `--set 'mcpReconstruct.tasks[0].fullType=Example.Type'`.

## Hex-Rays helpers (`mcpReconstruct.hexraysHelpers`)

On startup, after opening the IDA database, the server samples IL2CPP methods in Hex-Rays to auto-detect binary-specific
runtime helpers used for pseudocode noise stripping and GC write-barrier filtering. All fields default to `null` / `[]`
and usually need no manual configuration:

- `metadataInit` — IL2CPP `il2cpp_codegen_initialize_runtime_metadata` (`sub_*` called inside one-time
  `if (byte_... == 0) { sub_...(&...); byte_... = 1; }` guards).
- `nullReference` — `__noreturn` helper throwing `NullReferenceException` (`if (ptr == nullptr) sub_...();`).
- `indexOutOfRange` — `__noreturn` helper throwing `IndexOutOfRangeException` (`if (i >= arr->max_length) sub_...();`).
- `gcWriteBarrierGlobals` — addresses of Boehm GC write-barrier globals (`dword_*` incremental flag and `qword_*`
  dirty-page table pointers paired with `_m_prefetchw` and `_InterlockedCompareExchange64`).

Any value declared in `config/mcp-reconstruct.yaml` (or `--set`) overrides auto-detection. Startup logs to `stderr`
explicitly report for each field whether it was auto-detected (`INFO`), taken from config and matched/unverified
(`INFO`), missing (`WARN`), or disagreed with auto-detection (`WARN`, keeping the configured value).

## Protocol

The command prints one JSON line to `stdout` containing the loopback Streamable HTTP URL and per-task `Authorization`
headers; diagnostics go to `stderr`. Pass only the corresponding URL and header to each worker. The five tools are
`get_task_context`, `lookup`, `get_native`, `check_candidate`, and `report_note`.

`check_candidate` returns the full compact report and structured content without pagination. Missing evidence or
infrastructure failures are MCP tool errors. `nativeFactsPath` is populated on first check while the server runs.

Stop with `SIGINT` or `SIGTERM` to release IDA and remove the working copy. From TypeScript:

```ts
import { startReconstructionServer } from "./server.ts";

await using batch = await startReconstructionServer({
  inline: {
    workspaceRoot: "/path/to/workspaces",
    tasks: [{ fullType: "Example.Type", directory: "example" }],
  },
});
```

## Verification

```sh
deno task check
deno task test
```
