---
name: sfm-code-review
description: >-
  Reuse-first design, decomposition, and two-pass review protocol for SFM
  toolkit changes (.NET, Deno, Unity Editor template, shell scripts). Use before
  writing non-trivial toolkit code, before splitting work across parallel
  subagents, and before committing any toolkit change.
---

# SFM Code Review & Reuse Protocol

## 1. Before Writing Code (Reuse Inventory)

Before adding a parser, filesystem scanner, path resolver, YAML/JSON/SQLite helper, or config validator:

1. Search the shared layers first:
   - `.NET`: `tools/dotnet/Sfm.Common/`, `tools/dotnet/Sfm.Tools/Services/` (e.g. `UnityYamlParser`, `UnityMetaFileHelper`, `PathSafety`, `FileOps`, `LfsArchiveService`, `RoslynReferenceLoader`).
   - `Deno`: `tools/deno/lib/` (`config.ts`, `paths.ts`, `opencode/`, `reconstruct/`).
   - `Unity Editor`: `unity-project/template/Assets/Editor/Sfm/` shared helpers.
2. If logic is needed in two or more places, extract it into the owning shared layer instead of copying it.
3. Keep one source of truth for shared invariants (generated-file skip lists, `Resources/` rules, SQLite schemas, render-state enums, XR config keys). When an invariant crosses C# ↔ TypeScript, lock it with a contract test.
4. Put new subsystems in focused modules instead of bolting them onto existing large services.

## 2. Parallel Subagents

When delegating to parallel subagents:

- Settle shared types, helpers, and cross-module contracts **before** fanning out workers.
- Never force workers to reimplement helpers because shared files are marked read-only; either build the shared layer first or assign shared extraction to one explicit owner before parallel work starts.

## 3. Two-Pass Review Before Committing

Run `./tools/check.sh` (including `hygiene`), then launch **two independent read-only subagents in parallel** (`research` type, fresh context) to review the full `git diff` — one owning **Pass A** and one owning **Pass B**. Do not substitute an in-context self-review for independent subagents. Fix every valid Critical/High/Medium finding and re-run `./tools/check.sh` before committing.

### Pass A — Correctness & Boundaries
- Edge cases, error propagation (no silent `catch {}`), concurrency/disposal races, and idempotency.
- Cross-backend (`mono` vs `il2cpp`), cross-Unity-version (`2020.3` / `2022.3` / `6000`), and WSL ↔ Windows path/CRLF/quoting safety.
- Security/write boundaries (no traversal, no mutation of `original/files/` or sibling repos).

### Pass B — Architecture, DRY & Logic Drift
- **Reuse & hacks**: Can any custom parser, regex, or helper be replaced by an existing library (`YamlDotNet`, `UnityYamlParser`, `System.Text.Json`, `lib/reconstruct/`)?
- **Duplication**: Are there structural clones (even below `jscpd`'s token threshold) across services, CLIs, or tools?
- **Size & cohesion**: Does every touched file stay within `./tools/check.sh hygiene` (`tools/hygiene-baseline.json`) without inflating old caps? Should any >400-line new file be split cleanly by responsibility?
- **Logic drift**: Do all components touching the same concept (`Resources/`, `<guid8>/`, XR settings, generated-file exclusions, render states) agree on exact rules?
- **Subtraction**: What new code or tests can be deleted or simplified without losing coverage of high-cost invariants?
