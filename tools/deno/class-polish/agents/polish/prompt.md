Polish `{{relativePath}}` by writing `{{planFile}}` and verifying it with `{{verifyTool}}()` until `STATUS: PASS`.

- Target file (read-only): `{{targetFile}}`
- Plan file (writable): `{{planFile}}`
- Declared types: {{types}}

## Uninformative renameable symbols detected by Roslyn ({{uninformativeCount}})

{{symbolTable}}

## Outgoing neighbors referenced by this file (read-only)

{{neighborList}}

## Incoming files referencing this type (read-only)

{{incomingNeighborList}}

Read the target file and any relevant outgoing/incoming neighbors whose semantics clarify variable roles or cross-class
contracts, write `{{planFile}}` (or leave `{ "renames": [], "comments": [] }` if nothing adds value), and call
`{{verifyTool}}()`.
