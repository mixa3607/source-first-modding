# Reconstruction MCP

Serves evidence and candidate checks for recovered IL2CPP or Mono assemblies through a unified `ReconstructionBackend`
selected by `game.scriptingBackend` (`il2cpp` or `mono`):

- **`il2cpp` backend**: spawns one shared persistent `kuna serve` daemon ([Kuna](../../../vendor/kuna/README.md)) over
  `datasets.gameAssembly` and the [IL2CPP metadata](../../../extracted/il2cpp-metadata/README.md) bundle
  (`kuna-metadata.json` + `types.h` + `il2cpp.sqlite`), serializing requests and caching resolved results.
- **`mono` backend**: builds an ephemeral SQLite metadata/string index from `datasets.managedDir`
  (`original/files/<dataDir>/Managed/*.dll`) via `Sfm.Tools reconstruct mono-index`, disassembles CIL with obfuscator
  proxy resolution via `Sfm.Tools reconstruct mono-il`, and verifies candidates directly against the original Mono
  assembly.

The server takes no ownership of extracted data or candidate files.

## Run a batch

Prepare [decompiled C#](../../../extracted/decompiled-cs/README.md),
[Unity asset index](../../../extracted/unity-assets/README.md) (optional when set to `null`), and a Release build of
[Sfm.Tools](../../dotnet/Sfm.Tools/README.md). On `il2cpp`, also install [Kuna](../../../vendor/kuna/README.md) and
prepare [IL2CPP metadata](../../../extracted/il2cpp-metadata/README.md) and
[recovered assemblies](../../../extracted/cpp2il/README.md); on `mono`, ensure `datasets.managedDir` points at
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

- Shared sections live in [`game.yaml`](../../../game.yaml) (`game.scriptingBackend`, `kuna.*`, `datasets.*`) and can be
  overridden machine-locally in `game.local.yaml`.
- Tool-specific settings live under `mcpReconstruct:` (`assembly`, optional `sourceRoot` override, `workRoot`,
  `workspaceRoot`, `tasks`). When `mcpReconstruct.sourceRoot` is `null`, it defaults to
  `<datasets.decompiledRoot>/<mcpReconstruct.assembly>`.
- On `il2cpp`, `kuna.binary` resolves the Kuna executable, optional `kuna.il2cppDir` overrides the directory containing
  `kuna-metadata.json` / `types.h` (defaulting to the directory of `datasets.il2cppDatabase`), and `kuna.ssa` /
  `kuna.lang` configure `kuna serve`.
- To change one task field in place, use `--set 'mcpReconstruct.tasks[0].fullType=Example.Type'`.

## Protocol

The command prints one JSON line to `stdout` containing the loopback Streamable HTTP URL and per-task `Authorization`
headers; diagnostics go to `stderr`. Pass only the corresponding URL and header to each worker. The five tools are
`get_task_context`, `lookup`, `get_native`, `check_candidate`, and `report_note`.

`check_candidate` returns the full compact report and structured content without pagination. Missing evidence or
infrastructure failures are MCP tool errors. `nativeFactsPath` is populated on first check while the server runs.

Stop with `SIGINT` or `SIGTERM` to shut down the Kuna daemon and remove the temporary working directory. From
TypeScript:

```ts
import { startReconstructionServer } from "../lib/reconstruct/server.ts";
import { loadConfig } from "./config.ts";

const config = await loadConfig(["/path/to/batch.yaml"]);
await using batch = await startReconstructionServer(config);
```

Verify tool changes with `./tools/check.sh deno`.
