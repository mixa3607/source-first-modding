# Sfm.Il2Cpp

Headless `LibCpp2IL`-based IL2CPP metadata exporter. Reads `GameAssembly.dll` and `global-metadata.dat` directly and emits three artifacts in one pass:

- `kuna-metadata.json`: methods, concrete generics, `MetadataUsage` globals/strings, runtime layout offsets, enums, and decoded RGCTX tables for [`vendor/kuna/`](../../../vendor/kuna/README.md).
- `types.h`: C99 header laid out from runtime field offsets.
- `il2cpp.sqlite`: queryable SQLite + FTS5 metadata index consumed by [`Sfm.Tools`](../Sfm.Tools/README.md) and [`mcp-reconstruct`](../../deno/mcp-reconstruct/README.md).

## Usage

```bash
./tools/sfm-il2cpp.sh export \
  --game-assembly original/files/GameAssembly.dll \
  --metadata original/files/<Game>_Data/il2cpp_data/Metadata/global-metadata.dat \
  --output-dir extracted/il2cpp-metadata/output \
  [--unity-version <ver>] [--no-sqlite] [-o <path|->] [--log-level <level>]
```

- Structured JSON summary is written to `stdout` (or `--output` / `-o`).
- Diagnostic logs go to `stderr` (`--log-level` / `-l`, default `Information`).
- Requires the initialized [`vendor/cpp2il/`](../../../vendor/cpp2il/README.md) submodule (`LibCpp2IL`).
