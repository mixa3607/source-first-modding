# Lowered C# 9.0

Materializes Unity-compatible C# 9.0 source trees for all assemblies from
[`extracted/polished-cs/`](../polished-cs/README.md) by lowering C# 10–14
syntax (file-scoped namespaces, primary constructors, C# 14 `field`
auto-properties) via [`Sfm.Tools`](../../tools/Sfm.Tools/docs/lower.md) while
preserving XML documentation comments, and verifying each assembly compiles
under C# 9.0 against [`extracted/il2cpp-metadata/`](../il2cpp-metadata/README.md)
`DummyDll/`.

## Materialize `output/`

Run from the repository root:

```bash
./extracted/lowered-cs/extract.sh
```

Requires [`extracted/polished-cs/`](../polished-cs/README.md) (`output/<assembly>/`),
[`extracted/il2cpp-metadata/`](../il2cpp-metadata/README.md) (`output/DummyDll/`),
and a Release build of [`Sfm.Tools`](../../tools/Sfm.Tools/README.md).

Outputs:

- `output/<assembly>/` — deterministic C# 9.0 source tree and `<assembly>.csproj`
  (`LangVersion=9.0`) for each assembly produced by `polished-cs`.
