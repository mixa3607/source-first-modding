# Deno Tools Workspace

Single Deno workspace for repository-owned TypeScript tools, sharing one frozen lockfile and pinned dependencies in
[`deno.json`](deno.json). Conventions live in [`docs/deno-conventions.md`](../../docs/deno-conventions.md).

Components:

- [MCP bridge](mcp-bridge/README.md) — stdio bridge with catalog cache for local Streamable HTTP MCP endpoints
  (`unity-editor`, `unity-runtime`).
- [Reconstruction MCP](mcp-reconstruct/README.md) — shared IDA, metadata, Unity asset, and candidate check service.
- [Class Reconstruct CLI](class-reconstruct/README.md) — parallel OpenCode reconstruction batch runner.
- [Class Polish CLI](class-polish/README.md) — parallel OpenCode IL-verified cross-class polish batch runner.
- [Shader Reconstruct CLI](shader-reconstruct/README.md) — parallel OpenCode D3D11-WARP-verified shader reconstruction
  batch runner.
- [Docs Check CLI](docs-check/README.md) — validates repository Markdown files (Mermaid syntax, relative links, heading
  anchors, reference links, code fences, and YAML frontmatter).
- [IDA DB Builder CLI](ida-db/README.md) — orchestrates headless IDA Pro 9.5 `.i64` database creation over `ida-mcp`.

## Verification

```sh
./tools/check.sh deno
```
