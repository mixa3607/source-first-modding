# Lowered C#

Materializes Unity-compatible C# source trees targeting `game.langVersion` from
[`game.yaml`](../../game.yaml) for all assemblies in
[`extracted/polished-cs/`](../polished-cs/README.md) via
[`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/docs/lower.md) while preserving XML
documentation comments, and verifying each assembly compiles under that C#
version against [`extracted/il2cpp-metadata/`](../il2cpp-metadata/README.md)
`DummyDll/` (`il2cpp`) or `datasets.managedDir` (`mono`).

## Materialize `output/`

Run from the repository root:

```bash
./extracted/lowered-cs/extract.sh
```

Requires [`extracted/polished-cs/`](../polished-cs/README.md) (`output/<assembly>/`),
reference DLLs (`extracted/il2cpp-metadata/output/DummyDll/` on `il2cpp` or `datasets.managedDir` on `mono`),
`game.langVersion` set in [`game.yaml`](../../game.yaml), and a Release build of
[`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/README.md).

Outputs:

- `output/<assembly>/` — deterministic lowered source tree and
  `<assembly>.csproj` (`LangVersion` matching `game.langVersion`) for each
  assembly produced by `polished-cs`.
