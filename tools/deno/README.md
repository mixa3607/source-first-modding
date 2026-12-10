# Deno Tools Workspace

Single Deno workspace for repository-owned TypeScript tools, sharing one frozen lockfile and pinned dependencies in
[`deno.json`](deno.json). Conventions live in [`docs/deno-conventions.md`](../../docs/deno-conventions.md).

Components:

- [MCP bridge](mcp-bridge/README.md) — stdio bridge with catalog cache for local Streamable HTTP MCP endpoints
  (`unity-editor`, `unity-explorer`).
- [Reconstruction MCP](mcp-reconstruct/README.md) — shared IDA, metadata, Unity asset, and candidate check service.
- [Class Reconstruct CLI](class-reconstruct/README.md) — parallel OpenCode reconstruction batch runner.
- [Class Polish CLI](class-polish/README.md) — parallel OpenCode IL-verified cross-class polish batch runner.
- [Unity Project Bootstrap CLI](unity-project-bootstrap/README.md) — deterministic Unity project bootstrapper (asset
  sync, lowered script overlay, UPM package resolution, plugin/shader GUID rebinding, and compile verification).

## Verification

From this directory:

```sh
deno task check
deno task test
deno task lint
deno task fmt:check
```
