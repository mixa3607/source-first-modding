# IDA Pro 9.5 database

Run from the repository root:

```bash
./extracted/ida-db/extract.sh
```

Requires Bash, .NET 10 SDK ([`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/README.md)), Deno 2.9+ ([`tools/deno/ida-db/`](../../tools/deno/ida-db/README.md)), [`extracted/il2cpp-metadata/`](../il2cpp-metadata/README.md),
and **IDA Pro 9.5**'s built-in MCP server (`ida-mcp`, endpoint from `mcp.idaPro.url` in [`game.yaml`](../../game.yaml) / `game.local.yaml`) with the repository
disk mounted at the same absolute path.

Inputs:

- `original/files/GameAssembly.dll` (copied into a temporary `.extract.*/` directory so `original/files/` is never modified)
- `extracted/il2cpp-metadata/output/script.json`
- `extracted/il2cpp-metadata/output/il2cpp.h`
- `extracted/il2cpp-metadata/output/il2cpp.sqlite`

`output/` contains `GameAssembly.dll.i64` (IDA Pro **9.5** database with
IL2CPP types, C# enums, method names/signatures, typed string literals,
metadata slots with `dr_O` xrefs, and PE `.pdata` function boundaries applied),
a clean backup copy `GameAssembly.dll.i64.bak`,
and `extract.log`. `GameAssembly.dll.i64` is tracked in Git LFS; `*.bak` files
stay out of Git.

To inspect `GameAssembly.dll.i64` via the `ida-pro` MCP server:

- Call `open_database` with the absolute path to `extracted/ida-db/output/GameAssembly.dll.i64`.
- Release the lease with `close_database` when done.
