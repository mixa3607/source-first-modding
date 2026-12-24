# Recovered IL assemblies

```bash
./extracted/cpp2il/extract.sh
```

Requires `game.scriptingBackend: il2cpp`, [IL2CPP metadata](../il2cpp-metadata/README.md) (`output/kuna-metadata.json`), [Kuna](../../vendor/kuna/README.md), and [Cpp2IL](../../vendor/cpp2il/README.md).

Exports `native-hints.json` (schema v2) via `kuna il2cpp hints`, then runs `Cpp2IL --native-hints` against verified `original/files/`. Outputs recovered assemblies, `recovery-report.json` (consumed by `sfm-tools reconstruct triage` and `mcp-reconstruct`), and `extract.log` under `output/`. For C# decompilation, see [Decompiled C#](../decompiled-cs/README.md).
