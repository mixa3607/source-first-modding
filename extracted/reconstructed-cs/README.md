# Reconstructed C#

Assembles complete C# source trees for all reconstructed game and third-party
assemblies by overlaying committed LLM-reconstructed classes onto the decompiled
Cpp2IL baseline.

> [!NOTE]
> The reconstructed files under `overrides/` are produced by an LLM workflow
> ([`tools/deno/class-reconstruct/`](../../tools/deno/class-reconstruct/README.md))
> and are **nondeterministic (unstable)** across re-runs. They are committed
> directly in Git together with `manifests/<assembly>.json` so fresh clones do
> not need to re-run LLM reconstruction.

## Materialize `output/`

Run from the repository root:

```bash
./extracted/reconstructed-cs/extract.sh
```

Requires [`extracted/decompiled-cs/`](../decompiled-cs/README.md) (`output/cpp2il/<assembly>/` on `il2cpp` or `output/managed/<assembly>/` on `mono`) and reference DLLs from [`extracted/il2cpp-metadata/`](../il2cpp-metadata/README.md) (`output/DummyDll/` on `il2cpp`) or `datasets.managedDir` (`mono`).

Outputs:

- `output/<assembly>/` — independent copy of each target assembly (discovered from `manifests/*.json`, or from `reconstruct.userAssemblies` in `config/reconstruct.yaml` when running manifest-free on `mono`) with all committed files from `overrides/<assembly>/` applied on top, compiler-generated helper stubs removed, and `<assembly>.csproj` targeting `net10.0` with non-BCL references pointing to `DummyDll/` (`il2cpp`) or `datasets.managedDir` (`mono`).

## Committed provenance

- `overrides/<assembly>/` — verified reconstructed C# files, each stamped on its
  target type with `[Sfm.Reconstruction(Model = ..., Run = ..., Notes = ...)]`,
  plus `SfmReconstructionAttribute.cs` so the attribute resolves in C# tooling.
- `manifests/<assembly>.json` — per-class provenance (`fullType`, relative `path`,
  `model`, `run`, `verifiedAt`) and any `reconstruct_report_note` entries reported
  during reconstruction.

### Provenance `model` markers

`manifests/<assembly>.json` and `[Sfm.Reconstruction(Model = ...)]` distinguish
standard LLM runs from out-of-band passes:

- `<provider>/<model>` — blind LLM reconstruction from `tools/deno/class-reconstruct`.
- `audit-verified/surgical-fix` — **manual/agent surgical edits** applied on top
  of a blind LLM candidate against Hex-Rays pseudocode (fixing subtle semantic
  bugs or regressions) and verified by 2-pass `reconstruct check`. Query
  `manifests/*.json` for `"audit-verified/surgical-fix"` to get the exact list
  of manually edited classes.

## Refreshing `overrides/` from new runs

To export the latest verified candidates for an assembly from
`tools/deno/class-reconstruct/runs/` (stamping `[Sfm.Reconstruction(...)]` via
Roslyn and updating `manifests/<assembly>.json`):

```bash
./tools/sfm-tools.sh reconstruct export --assembly <assembly>
```

Requires a Release build of [`Sfm.Tools`](../../tools/Sfm.Tools/docs/reconstruct.md#reconstruct-export).
Pass `--verify-override <FullType>=<RunId>` if an older run task needs live
re-verification against the current checker before inclusion.
