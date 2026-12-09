# MCP bridge

Minimal stdio bridge with offline catalog cache for local Streamable HTTP MCP endpoints (`unity-editor` and
`unity-explorer`).

On startup it attempts to refresh the selected instance's cached `tools.json`; if the upstream server is unavailable, it
falls back to the saved catalog. Listing tools never contacts the upstream after startup. Every tool call opens and
closes its own upstream connection, so the next call works after a restart. Calls are never replayed automatically.

## Prerequisites

- A Release build of [Sfm.Tools](../../Sfm.Tools/README.md) (`dotnet build tools/Sfm.Tools/Sfm.Tools -c Release`).
- Configured instances in [`config/mcp-bridge.yaml`](../../../config/mcp-bridge.yaml).

## Commands

From this directory:

```sh
deno task run --set mcpBridge.instance=unity-explorer
deno task index --set mcpBridge.instance=unity-editor
```

- `serve` (default): run the stdio MCP bridge until stdin closes or `SIGINT`/`SIGTERM` arrives.
- `index`: refresh the cached catalog and fail rather than falling back to the old file.

Configuration is loaded via `Sfm.Tools config dump --tool mcp-bridge --format json` (merging
[`appsettings.yaml`](appsettings.yaml), [`game.yaml`](../../../game.yaml),
[`config/mcp-bridge.yaml`](../../../config/mcp-bridge.yaml), `game.local.yaml`, and `config/mcp-bridge.local.yaml`),
followed by repeatable `--config <path>` and `--set <path=value>` overrides. Relative `cachePath` entries in repository
layers resolve from the repository root.

For example, to override timeouts on a single run:

```sh
deno task run --set mcpBridge.instance=unity-explorer --set mcpBridge.timeouts.callMs=60000
```

## Verification

```sh
deno task check
deno task test
```

The test suite verifies instance loading through `Sfm.Tools` and runs an isolated upstream fixture on an ephemeral port
to verify offline fallback, reconnects, non-replay of failed mutations, `index`, and graceful `SIGTERM` shutdown.
