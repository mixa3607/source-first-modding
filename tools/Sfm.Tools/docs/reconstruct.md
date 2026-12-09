# `reconstruct`

Validate LLM-reconstructed C# classes against native IL2CPP facts and export verified overrides into `extracted/reconstructed-cs/`.

## `reconstruct check`

```sh
./tools/sfm-tools.sh reconstruct check \
  --file /path/to/Candidate.cs \
  --type Namespace.Class \
  --native-facts /path/to/native-facts.json \
  [--extra-facts /path/to/extra-facts.json] \
  [--repo-root .]
```

Options:

- `--file` (required) — candidate C# source file.
- `--type` (required) — full IL2CPP type name.
- `--native-facts` (required) — native facts JSON exported by [mcp-reconstruct](../../deno/mcp-reconstruct/README.md).
- `--extra-facts` — optional 1-level callee and generic method native facts for second-pass verification.
- `--repo-root` — repository root (defaults to the repository enclosing `--file`).

Requires recovered Cpp2IL assemblies, IL2CPP metadata, and the original game binary. Checks for decompiler artifacts, compiles against adapted copies of the recovered references, checks the type contract, and compares observed native calls, strings, own-field writes (including packed stores), and float constants, plus emits non-blocking warnings for missing per-method own-field reads. Native comparison does not establish behavioral equivalence.

Game-specific reconstruction settings live in [`config/reconstruct.yaml`](../../../config/reconstruct.yaml): `reconstruct.userAssemblies` lists game/plugin assemblies searched when resolving mangled IL2CPP types (defaults to `Assembly-CSharp` plus the target assembly), and `reconstruct.icfAliases` declares binary-specific MSVC `/OPT:ICF` / COMDAT callee aliases (`native`, `aliases`, optional `reason`).

Outputs a JSON report with native coverage to `stdout`. Exit codes:

- `0` — candidate passed all checks.
- `1` — candidate failed one or more checks.
- `2` — check could not complete (for example, missing or invalid native facts).

## `reconstruct export`

```sh
./tools/sfm-tools.sh reconstruct export \
  [--runs tools/deno/class-reconstruct/runs] \
  [--output extracted/reconstructed-cs] \
  [--verify-override Full.Type=RunId ...] \
  [--repo-root .]
```

Options:

- `--runs` — directory of `class-reconstruct` batch runs (defaults to `tools/deno/class-reconstruct/runs`).
- `--output` — dataset directory receiving `overrides/<assembly>/` and `manifests/<assembly>.json` (defaults to `extracted/reconstructed-cs`).
- `--verify-override` (repeatable) — include a non-`passed` run task (`<FullType>=<RunId>`) only if live `reconstruct check` passes against its `Candidate.cs` and `native-facts.json`.
- `--repo-root` — repository root (defaults to the repository enclosing the working directory).

Requires `extracted/decompiled-cs/output/cpp2il/Assembly-CSharp/` to map each type name to its relative C# file path.

Contracts:

- Picks the latest passed candidate per type across all run directories (by `verifiedAt`).
- Stamps `[Sfm.Reconstruction(Model = ..., Run = ..., Notes = ...)]` onto the target type via Roslyn (idempotently replacing any prior stamp) and writes `SfmReconstructionAttribute.cs`.
- Removes stale `.cs` files under `overrides/Assembly-CSharp/` that are no longer in the exported set and prunes empty directories.
- Writes `manifests/<assembly>.json` with per-class provenance and recorded `reconstruct_report_note` entries, and prints a JSON summary to `stdout`.
- Exits `0` on success, `2` on invalid input, missing baseline/candidate files, escaping paths, syntax errors, or failed `--verify-override` checks.
