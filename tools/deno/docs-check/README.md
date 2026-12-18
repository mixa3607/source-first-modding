# Docs Check CLI

Validates repository Markdown documentation using `remark` (`remark-parse` + `remark-gfm`), `github-slugger`, and
`mermaid.parse()` (no browser required).

## Checks

- **Mermaid diagrams**: parses every `` ```mermaid `` fenced block with `mermaid.parse()` and rejects empty or
  syntactically invalid diagrams.
- **Relative links & images**: verifies local file targets exist, stay inside the repository root, are non-empty, and do
  not use `file://` URLs.
- **Heading anchors**: verifies `#anchor` fragments (same-file and cross-file) against GitHub heading slugs.
- **Reference links**: verifies `[text][ref]` definitions exist.
- **Code fences & YAML frontmatter**: rejects unclosed fenced code blocks and malformed YAML frontmatter.

## Run

From [`tools/deno/`](../README.md) or this directory:

```sh
cd tools/deno
deno task docs-check
```

Or check specific files:

```sh
cd tools/deno/docs-check
deno task run --set 'docsCheck.files=[docs/workflow.md, README.md]'
```

Uses the standard `--tool docs-check` config layers ([`config.md`](../../dotnet/Sfm.Tools/docs/config.md),
[`deno-conventions.md`](../../../docs/deno-conventions.md)), with defaults in [`appsettings.yaml`](appsettings.yaml).

Outputs a JSON report to `stdout` and diagnostics to `stderr`. Exit codes: `0` when all checks pass, `1` when one or
more documentation issues are reported, `2` on invalid arguments or configuration errors.

## Verification

```sh
cd tools/deno/docs-check
deno task check
deno task test
```
