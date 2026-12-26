# Deno conventions

## Workspace and dependencies

All repository-owned supported Deno tools live in one Deno workspace under
[`tools/deno/`](../tools/deno/README.md), sharing pinned imports, formatting
rules, and one frozen lockfile in [`tools/deno/deno.json`](../tools/deno/deno.json).
Experiments under `research/` reuse that workspace configuration via
`--config ../../tools/deno/deno.json` instead of maintaining separate lockfiles.

Use these accepted libraries in repository-owned Deno code rather than
alternatives or handwritten reimplementations:

| Purpose | Library |
| --- | --- |
| Tests (only where a component needs them) | `Deno.test` + `jsr:@std/assert` |
| Command-line argument parsing | `jsr:@std/cli/parse-args` |
| Path manipulation | `jsr:@std/path` |
| Filesystem traversal and helpers | `jsr:@std/fs` |
| YAML parsing and serialization | `jsr:@std/yaml` |
| Markdown front matter extraction | `jsr:@std/front-matter` |
| Object deep merging | `jsr:@std/collections/deep-merge` |
| Stream conversion helpers | `jsr:@std/streams` |
| Diagnostic logging | `jsr:@std/log` |
| Schema validation | `npm:zod` |
| SQLite access | `node:sqlite` (`DatabaseSync`) |
| Model Context Protocol | `npm:@modelcontextprotocol/sdk` |
| Prompt / template rendering | `npm:liquidjs` |
| Unified text diffs | `npm:diff` |

Do not use `@std/cache`'s `memoize` for async operations that can fail
transiently (it caches rejected promises permanently); use
[`memoizeAsync`](../tools/deno/lib/cache.ts) instead.

## Configuration and CLI

Every Deno CLI uses [the shared config loader](../tools/deno/lib/config.ts) (`loadRepoToolConfigWithRoot`) and
[CLI helper](../tools/deno/lib/cli.ts):

- Base repository layers are resolved through `Sfm.Tools config dump --tool <name> --format json` (see
  [`tools/dotnet/Sfm.Tools/docs/config.md`](../tools/dotnet/Sfm.Tools/docs/config.md#layer-precedence) for the 5-layer order). Tool
  defaults live in `tools/deno/<tool>/appsettings.yaml` under a `camelCase` section matching the tool name; shared
  sections (`game`, `kuna`, `datasets`, `opencode`) live in [`game.yaml`](../game.yaml) and gitignored `game.local.yaml`.
- Modes or actions (when a tool has more than one) are positional subcommands.
- Options are limited to repeatable `--config <path>`, repeatable
  `--set <path=value>`, and `-h`/`--help`. Do not add per-field CLI flags or
  environment-variable config layers.
- Precedence is the 5 repository layers from `Sfm.Tools config dump` → `--config` files (in argument order) →
  `--set` assignments (in argument order) → strict `zod` schema validation.
- Objects merge by key and whole arrays replace earlier arrays. `--set` accepts
  YAML values (including `null`, numbers, booleans, and whole lists such as
  `classReconstruct.types=[A, B]`) as well as indexed element edits (`classReconstruct.types[0]=A`).
- Relative paths in repository layers and `--config` files resolve from the tool's path anchors (the repository root containing `game.yaml`). Relative paths in `--set` resolve from `Deno.cwd()`.
- Secrets and provider definitions belong in gitignored root `game.local.yaml`
  (see [`game.local.example.yaml`](../game.local.example.yaml)), with optional fallback to process environment
  variables. Domain modules receive validated configuration and never read
  `Deno.args` or `Deno.env` directly.

## Logging and signals

Configure `@std/log` through [`runCli`](../tools/deno/lib/cli.ts) at the entry
point (never at module top level) and route diagnostics to `stderr`. Keep
machine-readable `stdout`, CLI usage, and argument errors separate from
diagnostic logs. Handle `SIGINT`/`SIGTERM` with `withSignalAbort`.

## Static analysis & verification

Run all Deno checks (type-check, lint, format, tests, docs-check, type-aware Oxlint, and Knip production dead-code audit) via:

```sh
./tools/check.sh deno
```

Resolve all reported warnings and errors before committing; avoid comment suppressions when a clean fix exists. When adding a new CLI package to the workspace, register its entry point in [`tools/deno/knip.json`](../tools/deno/knip.json) and include its directory in [`tools/deno/tsconfig.json`](../tools/deno/tsconfig.json). File-size ceilings and clone limits are enforced by `./tools/check.sh hygiene` against [`tools/hygiene-baseline.json`](../tools/hygiene-baseline.json); put shared helpers under [`tools/deno/lib/`](../tools/deno/lib/).
