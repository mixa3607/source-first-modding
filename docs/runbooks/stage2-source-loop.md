# Stage 2 Runbook — Source Loop (`reconstruct` → `polish` → `lower`)

Recover compiling, IL2CPP-verified, clean C# sources targeting `game.langVersion` from Stage 1 decompiled outputs before **Hard-Lock #2 (Unity Handoff)**.

Tool contracts and flags live in [`tools/deno/class-reconstruct/README.md`](../../tools/deno/class-reconstruct/README.md), [`tools/deno/class-polish/README.md`](../../tools/deno/class-polish/README.md), [`tools/Sfm.Tools/docs/reconstruct.md`](../../tools/Sfm.Tools/docs/reconstruct.md), [`tools/Sfm.Tools/docs/polish.md`](../../tools/Sfm.Tools/docs/polish.md), and [`tools/Sfm.Tools/docs/lower.md`](../../tools/Sfm.Tools/docs/lower.md).

**Prerequisites:** IDA Pro 9.5 MCP must be running at `mcp.idaPro.url` with the repository mounted at the same POSIX path. Run only **one `class-reconstruct` batch at a time** (each batch holds a single shared lease on the IDA database).

## 1. Choose assembly scope with the operator

Inspect all non-Unity/non-BCL assemblies in `extracted/il2cpp-metadata/output/il2cpp.sqlite` alongside their `Properties/AssemblyInfo.cs` versions, then agree on one of two modes:

- **Mode 1 (Recommended — Exclude open-source / UPM / NuGet packages)**: Identify third-party libraries (UPM packages, NuGet DLLs, open-source Unity plugins, Asset Store binaries) and record them for Hard-Lock #2 (`config/unity-project-bootstrap.yaml`). Reconstruct only first-party game assemblies and proprietary/unidentified plugins.
- **Mode 2 (Full run)**: Reconstruct all non-engine assemblies without hunting down upstream packages.

Write the selected target assemblies into [`config/reconstruct.yaml`](../../config/reconstruct.yaml) under `reconstruct.userAssemblies` so cross-assembly mangled IL2CPP types resolve cleanly.

## 2. Quality triage & budget estimate

1. Optionally run Cpp2IL's quality analyzer (`measure.py --report-only`, see [`vendor/cpp2il/README.md`](../../vendor/cpp2il/README.md)) per target assembly for an assembly-wide health scorecard.
2. Scan candidate types per assembly:
   - Exclude pure `enum`, `interface`, and zero-method POD/const-only types (types with zero non-empty `rva` rows in `il2cpp.sqlite` `dump_methods`, which `class-reconstruct` rejects because there is no native code to inspect).
   - Flag files with Cpp2IL/ILSpy artifacts (`NoteDecompilerIssue`, `Cpp2ILHelpers`, `goto IL_`, `//IL_`, `IL_xxxx:`, `_002Ector`, `DecompilerException`, or `measure.py` silent corruption markers such as `null_init_deref`, `discarded_out`, `ptr_deref_cast`, `unsafe_as`, `empty_if`).
3. **Confirm scope and budget before launching workers**:
   - Verify configured providers/models in `game.local.yaml` and estimate class volume + token cost using the reference figures in [`docs/tested-stack.md`](../tested-stack.md) (recommend setting an API spend cap).
   - Recommend an **errors-first policy**: reconstruct artifact-bearing classes first (plus any compile-broken classes caught in Step 4.3), treating already-clean classes as an optional follow-up pass. Polishing entire assemblies is usually cheap enough to run on all files.
   - **Zero-artifact assemblies**: if a modular `.asmdef` assembly has zero classes to reconstruct, it will not produce a `reconstructed-cs/manifests/<asm>.json` — either wire it directly at Hard-Lock #2 via `localAssemblies` (`sourceDir: extracted/decompiled-cs/output/cpp2il/<asm>`), or run 1 class if you want it passed through `polish` + `lower`.

## 3. Persist batch configs under `config/runs/`

Because `tools/deno/class-*/runs/` is gitignored, **commit every batch configuration** under:
- `config/runs/class-reconstruct/<NN>-<assembly>-<batch>.yaml`
- `config/runs/class-polish/<NN>-<assembly>[-<batch>].yaml`

Launch batches with `--config <path>` instead of ephemeral `--set` overrides so the reconstruction history stays reproducible in Git.

By default (`steps: null`), `class-reconstruct` scales each task's step budget dynamically with decompiled file size (`stepBudget`) and aborts stalled loops early via `maxStalledChecks` — avoid disabling these guardrails on first-pass bulk batches.

## 4. Run a single-assembly pilot first

On a new game (especially modular `.asmdef` games), complete the **smallest** target assembly end-to-end before scaling:

1. **Reconstruct**:
   ```bash
   cd tools/deno/class-reconstruct
   deno task run --config ../../../config/runs/class-reconstruct/01-<asm>-errors.yaml
   ```
   - **Audit worker notes between every batch**: inspect `notes.jsonl` (`reconstruct_report_note`), slow tasks, and `check-failed` `check.json` files. Add verified MSVC `/OPT:ICF` COMDAT aliases to `config/reconstruct.yaml` (`reconstruct.icfAliases`) before launching the next batch so later workers do not fight the same folded symbol.
   - Retry failed tasks with a higher step cap if needed. For genuine checker edge cases closed via manual surgical edits verified by 2-pass `reconstruct check` (`audit-verified/surgical-fix`), write the edited `.cs` directly into `extracted/reconstructed-cs/overrides/<asm>/` and record it in `manifests/<asm>.json` **after** the final `reconstruct export` for that assembly (a subsequent `reconstruct export` regenerates the manifest and prunes overrides absent from `runs/`).
2. **Export & materialize `reconstructed-cs`**:
   ```bash
   ./tools/sfm-tools.sh reconstruct export --assembly <asm>
   rm -rf extracted/reconstructed-cs/output
   ./extracted/reconstructed-cs/extract.sh
   ```
3. **Whole-assembly compile gate**:
   Validate baseline compilation with `sfm-tools polish apply` using an empty plan (`{"renames":[],"comments":[]}`) and no `--output` (this applies stripped-attribute getter restoration and BCL reference normalization, avoiding false positives from raw `dotnet build`):
   ```bash
   ./tools/sfm-tools.sh polish apply \
     --project extracted/reconstructed-cs/output/<asm>/<asm>.csproj \
     --target extracted/reconstructed-cs/output/<asm>/<any-file.cs> \
     --plan /path/to/empty-plan.json
   ```
   - Files with zero static artifacts can still break compilation due to private BCL fields (`CS0122`, e.g. `List<T>.Enumerator._current`) or cross-class `*__BackingField` references (`CS1061`) once a referenced type receives real auto-properties.
   - Reconstruct any newly failing classes in a follow-up batch, re-export, re-materialize, and re-check until `compileErrors: []`.
4. **Polish**:
   `class-polish` automatically runs a baseline compile preflight before spawning workers.
   ```bash
   cd tools/deno/class-polish
   deno task run --config ../../../config/runs/class-polish/01-<asm>.yaml
   ./tools/sfm-tools.sh polish export --assembly <asm>
   rm -rf extracted/polished-cs/output
   ./extracted/polished-cs/extract.sh
   ```
   Confirm `passed: true`, `compileErrors: []`, and `ilDiffs: []`.
5. **Lower to `game.langVersion`**:
   ```bash
   rm -rf extracted/lowered-cs/output
   ./extracted/lowered-cs/extract.sh
   ```
   Confirm `passed: true`, `syntaxErrors: 0`, and `semanticErrors: 0`.

## 5. Scale across remaining assemblies (bottom-up)

Process remaining assemblies **bottom-up by domain dependency** (leaf data/format/utility assemblies first, top-level gameplay/UI assemblies last) so domain types are already understood before tackling callers (note: Stage 2 compiles each assembly against `DummyDll/*.dll`, not sibling `reconstructed-cs` outputs):

- Audit `notes.jsonl` and `check.json` between batches to harvest `/OPT:ICF` aliases early.
- Commit `config/runs/`, `extracted/reconstructed-cs/{overrides,manifests}/`, and `extracted/polished-cs/{plans,manifests}/` incrementally per assembly.

> [!NOTE]
> **Known Stage 2 blind spots to verify later in Stage 3a:** Deterministic Stage 2 gates verify compilation, type/attribute contracts, native facts, IL-equivalent polishing, and syntax lowering — not full semantic equivalence of method bodies. Across real games, surviving defects concentrate in three patterns:
> 1. Cpp2IL-dropped `try`/`catch`/`finally` exception handlers around I/O, networking, or parsing.
> 2. Subtle LLM body errors (swapped same-typed struct fields, unboxing boxed JSON integers as `(int)` instead of `(int)(long)`, or dropped property setters).
> 3. IL2CPP constructor inlining duplicated alongside a `new` call.

## 6. Stage 2 exit check

1. Every target assembly compiles cleanly in `extracted/reconstructed-cs/output/`, passes IL-equivalent polishing in `extracted/polished-cs/output/`, and lowers with 0 errors in `extracted/lowered-cs/output/`.
2. Check off `reconstructed-cs`, `polished-cs`, and `lowered-cs` in [`STATUS.md`](../../STATUS.md).
3. Proceed to [Hard-Lock #2: Unity Handoff](unity-handoff.md).
