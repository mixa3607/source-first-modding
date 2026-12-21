# Recovered IL assemblies

```bash
./extracted/cpp2il/extract.sh
```

Requires `game.scriptingBackend: il2cpp`, Python 3.11+, [Cpp2IL](../../vendor/cpp2il/README.md), and [IDA Pro database](../ida-db/README.md) with a running `ida-mcp` server (`IDA_MCP_URL` overrides `mcp.idaPro.url`).

Exports IDA hints from a disposable copy of the database, then runs Cpp2IL against verified `original/files/`. Outputs recovered assemblies, `recovery-report.json` (consumed by `sfm-tools reconstruct triage` and `mcp-reconstruct`), and `extract.log` under `output/`. For C# decompilation, see [Decompiled C#](../decompiled-cs/README.md).
