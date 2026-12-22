# Reconstructed C#

Assembles complete C# source trees for all reconstructed game and third-party
assemblies by overlaying committed LLM-reconstructed classes onto the decompiled
baseline (`Cpp2IL` on `il2cpp`, `Managed/*.dll` on `mono`).

> [!NOTE]
> The reconstructed files under `overrides/` are produced by an LLM workflow
> ([`tools/deno/class-reconstruct/`](../../tools/deno/class-reconstruct/README.md))
> and are **nondeterministic (unstable)** across re-runs. They are committed
> directly in Git so fresh clones do not need to re-run LLM reconstruction.

## Materialize `output/`

Run from the repository root:

```bash
./extracted/reconstructed-cs/extract.sh
```

Requires Bash, .NET 10 SDK ([`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/README.md)), [`extracted/decompiled-cs/`](../decompiled-cs/README.md) (`output/cs-code/<assembly>/`), and reference DLLs from [`extracted/il2cpp-metadata/`](../il2cpp-metadata/README.md) (`output/DummyDll/` on `il2cpp`) or `datasets.managedDir` (`mono`).

Outputs:

- `output/<assembly>/` — independent copy of each target assembly declared in `reconstruct.userAssemblies` in [`config/reconstruct.yaml`](../../config/reconstruct.yaml) with all committed files from `overrides/<assembly>/` applied on top, compiler-generated helper stubs removed, and `<assembly>.csproj` targeting `net10.0` with non-BCL references pointing to `DummyDll/` (`il2cpp`) or `datasets.managedDir` (`mono`).

## Committed provenance

- `overrides/<assembly>/` — verified reconstructed C# files, each stamped on its
  target type with `[Sfm.Reconstruction(Model = ..., Run = ..., Notes = ...)]`,
  plus `SfmReconstructionAttribute.cs` so the attribute resolves in C# tooling.

### Provenance `model` markers

`[Sfm.Reconstruction(Model = ...)]` distinguishes standard LLM runs from out-of-band passes:

- `<provider>/<model>` — blind LLM reconstruction from `tools/deno/class-reconstruct`.
- `audit-verified/surgical-fix` — **manual/agent surgical edits** applied on top
  of a blind LLM candidate against Hex-Rays pseudocode (fixing subtle semantic
  bugs or regressions) and verified by 2-pass `reconstruct check`.

## Refreshing `overrides/` from new runs

To export the latest verified candidates for an assembly from
`tools/deno/class-reconstruct/runs/` (stamping `[Sfm.Reconstruction(...)]` via
Roslyn):

```bash
./tools/sfm-tools.sh reconstruct export --assembly <assembly>
```

Requires a Release build of [`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/docs/reconstruct.md#reconstruct-export).

## Migrating across a game version bump

After updating `extracted/decompiled-cs/` for a new game version, run [`sfm-tools reconstruct migrate`](../../tools/dotnet/Sfm.Tools/docs/reconstruct.md#reconstruct-migrate) to carry over unchanged overrides and move changed/broken files into gitignored `stale/<assembly>/`. Subsequent `class-reconstruct` runs automatically stage matching `stale/` files as read-only delta references (`PreviousOverride.cs`), and `reconstruct export` clears resolved `stale/` entries.
