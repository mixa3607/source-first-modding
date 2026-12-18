# Stage 2 Runbook — Source Loop (`reconstruct` → `polish` → `lower`)

Recover compiling, verified, clean C# sources targeting `game.langVersion` from Stage 1 decompiled outputs before **Hard-Lock #2 (Unity Handoff)**.

Tool contracts and flags live in [`tools/deno/class-reconstruct/README.md`](../../tools/deno/class-reconstruct/README.md), [`tools/deno/class-polish/README.md`](../../tools/deno/class-polish/README.md), [`tools/dotnet/Sfm.Tools/docs/reconstruct.md`](../../tools/dotnet/Sfm.Tools/docs/reconstruct.md), [`tools/dotnet/Sfm.Tools/docs/polish.md`](../../tools/dotnet/Sfm.Tools/docs/polish.md), and [`tools/dotnet/Sfm.Tools/docs/lower.md`](../../tools/dotnet/Sfm.Tools/docs/lower.md).

**Prerequisites (`il2cpp` only):** IDA Pro 9.5 MCP must be running at `mcp.idaPro.url` with the repository mounted at the same POSIX path. Run only **one `class-reconstruct` batch at a time** (each batch holds a single shared lease on the IDA database).

> [!TIP]
> **Mono workflow (`game.scriptingBackend: mono`):** Because `original/files/<dataDir>/Managed/*.dll` already contains original managed IL, IDA Pro is never needed:
> 1. Declare first-party assemblies in [`config/reconstruct.yaml`](../../config/reconstruct.yaml) under `reconstruct.userAssemblies`.
> 2. **Clean Mono assemblies** can skip `class-reconstruct` and go straight to `./extracted/reconstructed-cs/extract.sh` (plus minimal manual overrides in `overrides/<asm>/` for isolated C# syntax edge cases). **Obfuscated or ILSpy-broken Mono classes** (control-flow flattening, `goto IL_`, ConfuserEx `privatescope` proxies, decompiler failures) can be repaired with the same `class-reconstruct` CLI — it automatically selects the Mono backend (`Managed/*.dll` + CIL disassembly with proxy resolution) and exports overrides cleanly via `sfm-tools reconstruct export`.
> 3. Optionally run `class-polish` for IL-verified local/parameter renames and XML `<summary>` comments (works on Mono projects out of the box), or run `./extracted/polished-cs/extract.sh` in pass-through mode when `plans/` is absent.
> 4. Run `./extracted/lowered-cs/extract.sh` to lower ILSpy C# syntax to `game.langVersion` and verify `0` syntax and semantic errors.

## 1. Choose assembly scope with the operator (`il2cpp`)

Inspect all non-Unity/non-BCL assemblies in `extracted/il2cpp-metadata/output/il2cpp.sqlite` alongside their `Properties/AssemblyInfo.cs` versions, then agree on one of two modes:

- **Mode 1 (Recommended — Exclude open-source / UPM / NuGet packages)**: Identify third-party libraries (UPM packages, NuGet DLLs, open-source Unity plugins, Asset Store binaries) and record them for Hard-Lock #2 (`config/unity-project-bootstrap.yaml`). Reconstruct only first-party game assemblies and proprietary/unidentified plugins.
- **Mode 2 (Full run)**: Reconstruct all non-engine assemblies without hunting down upstream packages.

Write the selected target assemblies into [`config/reconstruct.yaml`](../../config/reconstruct.yaml) under `reconstruct.userAssemblies` so cross-assembly mangled IL2CPP types resolve cleanly.

## 2. Quality triage & budget estimate

1. Run [`sfm-tools reconstruct triage`](../../tools/dotnet/Sfm.Tools/docs/reconstruct.md#reconstruct-triage) per target assembly to generate a prioritized JSON queue (works for both `il2cpp` and `mono`):
   ```bash
   ./tools/sfm-tools.sh reconstruct triage --assembly <asm>
   ```
   - Automatically combines whole-assembly Roslyn compile errors, static decompiler/silent-corruption patterns (`NoteDecompilerIssue`, `ILSpyError`, `DecompilationFailed`, `ILLabel`, `NullInitDeref`, `NullReceiverCall`, `DiscardedOut`, `PtrDerefCast`, `UnsafeArtifact`, `EmptyIf`), and Cpp2IL's `extracted/cpp2il/output/recovery-report.json` (including `NativeExceptionHandler` and `UninitializedLocalRead`), while filtering out non-reconstructable `enum`, `interface`, and zero-RVA POD types via `il2cpp.sqlite`.
   - Use `recommendedTypes.tier1` (hard compile errors, `NoteDecompilerIssue`, missing native EH, silent corruption) for the first reconstruction wave, followed by `recommendedTypes.tier2` (`CS0122`/`CS1061` cascades, `goto IL_`, mangled names) as needed; `tier3` clean types are skipped in errors-first mode.
   - Pass `--project extracted/reconstructed-cs/output/<asm>/<asm>.csproj` mid-Stage-2 to re-triage remaining compile or artifact issues after exporting a batch.
2. **Confirm scope and budget before launching workers**:
   - If LLM provider setup was deferred in Stage 0, configure `opencode.providers` / `opencode.env` in `game.local.yaml` now (using `sk-replace-me` placeholders so the operator pastes keys directly into the file).
   - Estimate class volume, rough wall time, and token/dollar/quota impact using [`docs/tested-stack.md`](../tested-stack.md) (recommend setting an API spend cap).
   - Recommend an **errors-first policy**: reconstruct artifact-bearing classes first (plus any compile-broken classes caught in Step 4.3), treating already-clean classes as an optional follow-up pass. Polishing entire assemblies is usually cheap enough to run on all files.
   - **Zero-artifact assemblies**: if a modular `.asmdef` assembly has zero classes to reconstruct, it will not produce a `reconstructed-cs/manifests/<asm>.json` — either wire it directly at Hard-Lock #2 via `localAssemblies` (`sourceDir: extracted/decompiled-cs/output/cpp2il/<asm>`), or run 1 class if you want it passed through `polish` + `lower`.

## 3. Persist batch configs under `config/runs/`

Because `tools/deno/class-*/runs/` is gitignored, **commit every batch configuration** under:
- `config/runs/class-reconstruct/<NN>-<assembly>-<batch>.yaml`
- `config/runs/class-polish/<NN>-<assembly>[-<batch>].yaml`

Launch batches with `--config <path>` instead of ephemeral `--set` overrides so the reconstruction history stays reproducible in Git:

```yaml
# Example: config/runs/class-reconstruct/01-Assembly-CSharp-errors.yaml
classReconstruct:
  assembly: Assembly-CSharp
  types:
    - Game.Scripts.ExampleType
```

> [!IMPORTANT]
> If you enable `classPolish.renameObfuscatedPrivateMembers: true` for obfuscated assemblies, set it in `config/class-polish.yaml` (not only inside `config/runs/class-polish/*.yaml`), because `./extracted/polished-cs/extract.sh` reads that setting via `--tool class-polish` during whole-assembly materialization.

## 4. Run a single-assembly pilot first

On a new game (especially modular `.asmdef` games), complete the **smallest** target assembly end-to-end before scaling:

1. **Reconstruct**:
   ```bash
   cd tools/deno/class-reconstruct
   deno task run --config ../../../config/runs/class-reconstruct/01-<asm>-errors.yaml
   ```
   - **Audit worker notes between every batch**: inspect `notes.jsonl` (`reconstruct_report_note`), slow tasks, and `check-failed` `check.json` files. Add verified MSVC `/OPT:ICF` COMDAT aliases to `config/reconstruct.yaml` (`reconstruct.icfAliases`) before launching the next batch so later workers do not fight the same folded symbol.
   - **Retry & partial batches**: interrupted or quota-aborted batches still record passed tasks in `summary.json` and are picked up by `reconstruct export`, so follow-up batch configs only need to include failed or unstarted types (with a higher step cap if needed). For genuine checker edge cases closed via manual surgical edits verified by 2-pass `reconstruct check` (`audit-verified/surgical-fix`), write the edited `.cs` directly into `extracted/reconstructed-cs/overrides/<asm>/` and record it in `manifests/<asm>.json` **after** the final `reconstruct export` for that assembly (a subsequent `reconstruct export` regenerates the manifest and prunes overrides absent from `runs/`).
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

(Known semantic blind spots of deterministic Stage 2 gates are documented in [`docs/tested-stack.md`](../tested-stack.md#recurring-stage-2-reconstruction-blind-spots) and audited in Stage 3a.)

## 6. Stage 2 exit check

1. Every target assembly compiles cleanly in `extracted/reconstructed-cs/output/`, passes IL-equivalent polishing in `extracted/polished-cs/output/`, and lowers with 0 errors in `extracted/lowered-cs/output/`.
2. Check off `reconstructed-cs`, `polished-cs`, and `lowered-cs` in [`STATUS.md`](../../STATUS.md).
3. Proceed to [Hard-Lock #2: Unity Handoff](unity-handoff.md).
