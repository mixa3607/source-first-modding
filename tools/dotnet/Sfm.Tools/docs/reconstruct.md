# `reconstruct`

Validate LLM-reconstructed C# classes against IL2CPP native facts or Mono CIL metadata and export verified overrides into `extracted/reconstructed-cs/`.

## `reconstruct check`

```sh
./tools/sfm-tools.sh reconstruct check \
  --file /path/to/Candidate.cs \
  --type Namespace.Class \
  [--assembly Assembly-CSharp] \
  [--native-facts /path/to/native-facts.json] \
  [--extra-facts /path/to/extra-facts.json] \
  [--backend il2cpp|mono] \
  [--managed-dir /path/to/Managed] \
  [--repo-root .]
```

Options:

- `--file` (required) — candidate C# source file.
- `--type` (required) — full type name.
- `--assembly` — target assembly name without `.dll` (defaults to `Assembly-CSharp`).
- `--native-facts` — native facts JSON exported by [mcp-reconstruct](../../../deno/mcp-reconstruct/README.md) (required on `il2cpp`; unused on `mono`).
- `--extra-facts` — optional 1-level callee and generic method native facts for second-pass verification (`il2cpp`).
- `--backend` — override `game.scriptingBackend` (`il2cpp` or `mono`).
- `--managed-dir` — override `datasets.managedDir` on `mono`.
- `--repo-root` — repository root (defaults to the repository enclosing `--file`).

Backend behavior:

- **`il2cpp`**: requires recovered Cpp2IL assemblies, IL2CPP metadata, and `GameAssembly.dll`. Checks decompiler artifacts, compiles against adapted references, verifies the type/attribute contract, and compares native calls, strings, own-field writes (including packed stores), float constants, and catch handlers (plus non-blocking own-field read warnings).
- **`mono`**: requires `datasets.managedDir` (`original/files/<dataDir>/Managed`). Extracts CIL facts directly from `<assembly>.dll` via `AsmResolver.DotNet` (unwrapping `privatescope`/invisible-Unicode obfuscator proxy thunks, permitting `unsafe` only when original IL uses unmanaged pointers/fixed buffers, and skipping non-C#-identifier private obfuscator members), compiles against `Managed/*.dll`, verifies the metadata/attribute contract, and checks CIL calls, strings, own-field writes/reads, float constants, and catch handlers.

Semantic comparison does not establish full behavioral equivalence.

Game-specific reconstruction settings live in [`config/reconstruct.yaml`](../../../../config/reconstruct.yaml): `reconstruct.userAssemblies` lists game/plugin assemblies searched when resolving types (defaults to `Assembly-CSharp` plus the target assembly), and `reconstruct.icfAliases` declares binary-specific MSVC `/OPT:ICF` / COMDAT callee aliases (`il2cpp`, entries `{ native, aliases, reason? }`).

Outputs a JSON report with method coverage to `stdout`. Exit codes:

- `0` — candidate passed all checks.
- `1` — candidate failed one or more checks.
- `2` — check could not complete (for example, missing assembly or invalid native facts).

## `reconstruct il2cpp-index`, `reconstruct mono-index`, `reconstruct mono-il`, `reconstruct pe-inspect` & `reconstruct retarget-csproj`

Support commands used by Stage 1/2 extraction recipes and [mcp-reconstruct](../../../deno/mcp-reconstruct/README.md):

- `reconstruct il2cpp-index --input-dir <dir> [--output <path.sqlite>]` — builds `il2cpp.sqlite` from `Il2CppDumper` outputs (`DummyDll/`, `script.json`, and optional `stringliteral.json`), including `function_ranges` and FTS5 tables (`fts_types`, `fts_script_methods`, `fts_methods`, `fts_strings`).
- `reconstruct mono-index --managed-dir <dir> --output <path.sqlite> [--assembly Assembly-CSharp]` — builds a temporary SQLite index of types, fields, methods, and target-assembly `ldstr` literals from `Managed/*.dll`.
- `reconstruct mono-il --managed-dir <dir> --type <FullType> --target <query>... [--assembly Assembly-CSharp] [--raw] [--instruction-offset 0] [--instruction-limit 180]` — disassembles matching CIL methods (or cross-class `Type.Method` / `0x06...` tokens) with inline `// proxy -> ...` annotations for obfuscator forwarding thunks unless `--raw` is set.
- `reconstruct pe-inspect --game-assembly <path> [--funclet-va <hex>]...` — reads PE image bounds (`imageBase`, `imageEnd`) and MSVC x64 FH3/FH4 catch funclets from `GameAssembly.dll` via streaming `PEReader`.
- `reconstruct retarget-csproj --project <csproj> --ref-dir <dir> [--assembly <name>] [--hint-base-dir <dir>] [--clean-generated]` — updates a decompiled `.csproj` in place to `Library`/`net10.0`, rewrites non-BCL `<Reference><HintPath>` entries against `DummyDll/` or `Managed/`, and optionally strips `Properties/` and compiler/Cpp2IL-generated `.cs` files via Roslyn syntax inspection.
- `reconstruct decompile --input-dir <dir> --output-dir <dir> [--reference-dir <dir>]... [--lang-version <ver>] [--target-framework <tfm>] [--force-library] [--hint-base-dir <dir>]` — decompiles `*.dll` assemblies into compilable C# projects at the target C# version using embedded `ICSharpCode.Decompiler`.

## `reconstruct export`

```sh
./tools/sfm-tools.sh reconstruct export \
  [--runs tools/deno/class-reconstruct/runs] \
  [--output extracted/reconstructed-cs] \
  [--assembly Assembly-CSharp] \
  [--repo-root .]
```

Options:

- `--runs` — directory of `class-reconstruct` batch runs (defaults to `tools/deno/class-reconstruct/runs`).
- `--output` — dataset directory receiving `overrides/<assembly>/` (defaults to `extracted/reconstructed-cs`).
- `--assembly` — target assembly name without `.dll` (defaults to `Assembly-CSharp`).
- `--repo-root` — repository root (defaults to the repository enclosing the working directory).

Requires `datasets.decompiledRoot/<assembly>/` (`output/cpp2il/` on `il2cpp`, `output/managed/` on `mono`) to map each type name to its relative C# file path.

Contracts:

- Picks the latest passed candidate per type across all run directories (by `verifiedAt`).
- Stamps `[Sfm.Reconstruction(Model = ..., Run = ..., Notes = ...)]` onto the target type via Roslyn (idempotently replacing any prior stamp), writes `SfmReconstructionAttribute.cs`, and preserves existing overrides for types absent from `runs/`.
- Exits `0` on success, `2` on invalid input, missing baseline/candidate files, or syntax errors.

## `reconstruct migrate`

```sh
./tools/sfm-tools.sh reconstruct migrate \
  (--prev <version> | --prev-dir <dir>) \
  [--assembly Assembly-CSharp | --all] \
  [--dataset extracted/reconstructed-cs] \
  [--dry-run] \
  [--repo-root .]
```

Carries over committed `extracted/reconstructed-cs/overrides/` across a game version bump by comparing `--prev <version>` (`extracted/.prev-<ver>/decompiled-cs/output/{managed|cpp2il}`) or `--prev-dir <dir>` against `datasets.decompiledRoot` (normalizing volatile RVA/VA/token annotations) and verifying whole-assembly Roslyn compilation in memory against the new assembly references:

- **`keptUnchanged`** — upstream decompiled body is unchanged and the override still compiles against the new assemblies.
- **`merged3Way`** (`mono`) — upstream body changed, `git merge-file` merged the override cleanly without conflicts, and the merged source compiles cleanly.
- **`deletedUpstream` / `stashedStale`** — target file or assembly was removed upstream, had a merge/compile conflict, or (`il2cpp`) changed upstream and needs delta reconstruction; moved out of active `overrides/<assembly>/` into `stale/<assembly>/` (gitignored).

## `reconstruct triage`

```sh
./tools/sfm-tools.sh reconstruct triage \
  [--assembly Assembly-CSharp] \
  [--project /path/to/Assembly-CSharp.csproj] \
  [--recovery-report /path/to/recovery-report.json] \
  [--include-clean] \
  [--include-non-reconstructable] \
  [--top N] \
  [--repo-root .]
```

Prioritizes classes for Stage 2 reconstruction across both `il2cpp` and `mono` backends by combining:

1. Whole-assembly Roslyn compile diagnostics (loaded with `DummyDllMetadataPatcher` via `ProjectLoader`), separating hard compile errors from `CS0122`/`CS1061` accessibility/backing-field cascades.
2. Static decompiler artifact and silent-corruption patterns (`ArtifactScanner`: `NoteDecompilerIssue`, `ILSpyError`, `DecompilationFailed`, `ILLabel`, `NullInitDeref`, `NullReceiverCall`, `DiscardedOut`, `PtrDerefCast`, `UnsafeArtifact`, `ConstCondBranch`, `EmptyIf`, `MangledCompilerName`, `BackingFieldArtifact`).
3. Cpp2IL's `recovery-report.json` (auto-detected under `datasets.cpp2ilOutput` on `il2cpp`, rolling nested/compiler-generated types such as `Outer+<Run>d__1` up to their enclosing top-level type).
4. Optional `il2cpp.sqlite` RVA counts to exclude non-reconstructable `enum`, `interface`, and zero-RVA POD types (unless they fail to compile or `--include-non-reconstructable` is set).

Assigns every type to a tier (`1` critical broken bodies / missing native EH / hard compile errors, `2` cleanup / `CS0122`/`CS1061` cascades / `goto IL_`, `3` clean) and emits JSON with `summary`, `recommendedTypes` (`tier1`, `tier2`), and sorted per-type `types` entries. Exits `0` on success, `2` on invalid input or missing project.
