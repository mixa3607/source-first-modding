# MCP bridge

Minimal stdio bridge with offline catalog cache for local Streamable HTTP MCP endpoints (`unity-editor` and
`unity-runtime`).

On startup it attempts to refresh the selected instance's cached `tools.json`; if the upstream server is unavailable, it
falls back to the saved catalog. Listing tools never contacts the upstream after startup. Every tool call opens and
closes its own upstream connection, so the next call works after a restart. Calls are never replayed automatically.

## Prerequisites

- A Release build of [Sfm.Tools](../../dotnet/Sfm.Tools/README.md) (`dotnet build tools/dotnet/Sfm.Tools -c Release`).
- Configured instances in [`config/mcp-bridge.yaml`](../../../config/mcp-bridge.yaml).

## Commands

From this directory:

```sh
deno task run --set mcpBridge.instance=unity-runtime
deno task index --set mcpBridge.instance=unity-editor
```

- `serve` (default): run the stdio MCP bridge until stdin closes or `SIGINT`/`SIGTERM` arrives.
- `index`: refresh the cached catalog and fail rather than falling back to the old file (run after upgrading an upstream
  MCP server so offline `tools.json` stays current).

## Configured instances

Instances are declared in [`config/mcp-bridge.yaml`](../../../config/mcp-bridge.yaml) and wired into
[`.opencode/opencode.jsonc`](../../../.opencode/opencode.jsonc) and `.agents/plugins/`:

- `unity-editor` (`http://127.0.0.1:18080/mcp`) — started by `./Tools/unity.sh open` inside `unityProject.localDir`.
- `unity-runtime` (`http://127.0.0.1:17891/mcp`) — served by `Sfm.Mods.RuntimeMcp` in
  [`profiles/baseline/profile.yaml`](../../../profiles/baseline/profile.yaml) when the modded game is running; compiles
  `execute_csharp` snippets on the host via `Sfm.Tools profile compile-eval` before dispatching to the game.

Uses the standard `--tool mcp-bridge` config layers ([`config.md`](../../dotnet/Sfm.Tools/docs/config.md),
[`deno-conventions.md`](../../../docs/deno-conventions.md)), with defaults in [`appsettings.yaml`](appsettings.yaml).
Relative `cachePath` entries in repository layers resolve from the repository root.

For example, to override timeouts on a single run:

```sh
deno task run --set mcpBridge.instance=unity-runtime --set mcpBridge.timeouts.callMs=60000
```

## Verification

```sh
deno task check
deno task test
```

The test suite verifies instance loading through `Sfm.Tools` and runs an isolated upstream fixture on an ephemeral port
to verify offline fallback, reconnects, non-replay of failed mutations, `index`, and graceful `SIGTERM` shutdown.
