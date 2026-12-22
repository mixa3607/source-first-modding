# `polish`

Roslyn + AsmResolver tooling for IL-verified cross-class renaming of locals/parameters and XML `<summary>` documentation in target C# assemblies.

All subcommands emit structured JSON to `stdout` and logs to `stderr`.

## `polish scan`

```sh
./tools/sfm-tools.sh polish scan \
  --project extracted/reconstructed-cs/output/Assembly-CSharp/Assembly-CSharp.csproj \
  [--overrides extracted/reconstructed-cs/overrides/Assembly-CSharp] \
  [--top 50] \
  [--rename-obfuscated-private-members]
```

Enumerates non-generated C# files in the project and counts uninformative local and parameter names. Pass `--top 0` to return every non-generated file.

## `polish inspect`

```sh
./tools/sfm-tools.sh polish inspect \
  --project extracted/reconstructed-cs/output/Assembly-CSharp/Assembly-CSharp.csproj \
  --target path/to/Target.cs \
  [--max-incoming 20] \
  [--rename-obfuscated-private-members]
```

Reports renameable local/parameter symbols (including named-argument call-site restrictions), commentable targets (types, methods, constructors, fields, enum members, properties), outgoing referenced types (`neighbors`), and incoming files referencing the file's top-level types (`incomingNeighbors`, ordered by reference count).

## `polish apply`

```sh
./tools/sfm-tools.sh polish apply \
  --project extracted/reconstructed-cs/output/Assembly-CSharp/Assembly-CSharp.csproj \
  --target path/to/Target.cs \
  --plan path/to/plan.json \
  [--output path/to/Polished.cs] \
  [--rename-obfuscated-private-members]
```

Applies a single declarative JSON plan (`{ "renames": [...], "comments": [...] }`) via Roslyn and verifies whole-assembly IL equivalence with AsmResolver:

- By default, only local variables and method/indexer parameters may be renamed; types, fields, properties, methods, events, `nameof(...)` targets, anonymous-type members, and named-argument call-site parameters are rejected.
- With `--rename-obfuscated-private-members`, strictly `private` obfuscated fields and ordinary methods in single-file types are also eligible, excluding serialized fields (`[SerializeField]`, `[SerializeReference]`, etc.), virtual/override/extern/interface methods, `nameof(...)` targets, and names appearing in any string literal in the assembly.
- Shadowing, member-name, and overlapping-scope collisions are rejected before emit.
- Whole-assembly before/after emit verifies identical types, members, custom attributes, signatures, exception handlers, locals, and normalized CIL instruction streams (allowing only explicitly authorized renames and their compiler-generated closure/state-machine counterparts).
- Empty plans (`{ "renames": [], "comments": [] }`) pass cleanly without modifying source.
- `--output` is written only when verification passes.

Exit codes: `0` passed, `1` validation/compile/IL verification failed, `2` startup/IO error.

## `polish apply-batch`

```sh
./tools/sfm-tools.sh polish apply-batch \
  --project extracted/reconstructed-cs/output/Assembly-CSharp/Assembly-CSharp.csproj \
  --plans extracted/polished-cs/plans/Assembly-CSharp \
  [--output path/to/output-dir] \
  [--rename-obfuscated-private-members]
```

Loads the project once, applies all `<relative>.cs.json` plans under `--plans`, verifies whole-assembly IL equivalence in a single before/after emit, and writes modified files only if every plan validates and the whole-assembly IL check passes. Missing or empty `--plans` succeeds as a no-op.

## `polish export`

```sh
./tools/sfm-tools.sh polish export \
  [--runs tools/deno/class-polish/runs] \
  [--output extracted/polished-cs] \
  [--assembly Assembly-CSharp] \
  [--repo-root .]
```

Selects the latest `passed` run per relative file for `--assembly` (defaults to `Assembly-CSharp`) across `runs/*/summary.json`, writes canonical non-empty plans to `plans/<assembly>/<relative>.cs.json` (preserving pre-existing plans for files absent from `runs/`), clears matching `stale/<assembly>/<relative>.cs.json` entries, and removes any previously exported plan whose latest run produced an empty plan.

## `polish migrate`

```sh
./tools/sfm-tools.sh polish migrate \
  [--assembly Assembly-CSharp | --all] \
  [--dataset extracted/polished-cs] \
  [--reconstructed-root extracted/reconstructed-cs/output] \
  [--rename-obfuscated-private-members] \
  [--dry-run] \
  [--repo-root .]
```

Validates committed `extracted/polished-cs/plans/` against materialized `reconstructed-cs/output/<assembly>/` assemblies (checking plan targets, Roslyn application, and AsmResolver IL equivalence):

- **`keptValid`** — plan still applies cleanly and preserves IL equivalence against the new baseline.
- **`deletedUpstream` / `stashedStale`** — target assembly or C# file was removed upstream, or the plan no longer validates/verifies against the updated source; moved out of `plans/<assembly>/` into sibling gitignored `stale/<assembly>/`.
