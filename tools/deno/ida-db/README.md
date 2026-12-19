# IDA DB Builder CLI

Orchestrates headless `.i64` database creation against **IDA Pro 9.5**'s Streamable HTTP MCP server (`ida-mcp`),
bootstrapping [`extracted/ida-db/apply_il2cpp.py`](../../../extracted/ida-db/apply_il2cpp.py) once inside the IDA
database lease and executing all IL2CPP metadata phases in batches.

Invoked by [`extracted/ida-db/extract.sh`](../../../extracted/ida-db/extract.sh). Configuration layers follow
[`docs/deno-conventions.md`](../../../docs/deno-conventions.md): `mcp.idaPro.url` comes from
[`game.yaml`](../../../game.yaml) / `game.local.yaml`, while phase timeouts and `methodBatchSize` default from
[`appsettings.yaml`](appsettings.yaml).

## Usage

From `tools/deno/ida-db/`:

```sh
deno task run \
  --set idaDb.binary=/path/to/work/GameAssembly.dll \
  --set idaDb.scriptJson=/path/to/script.json \
  --set idaDb.il2cppH=/path/to/il2cpp.h \
  --set idaDb.il2cppDb=/path/to/il2cpp.sqlite
```
