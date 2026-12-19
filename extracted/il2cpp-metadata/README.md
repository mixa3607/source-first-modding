# IL2CPP metadata

Run from the repository root:

```bash
./extracted/il2cpp-metadata/extract.sh
```

Requires Bash, .NET 10 SDK ([`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/README.md)), and the installed self-contained
[`vendor/il2cpp-dumper/`](../../vendor/il2cpp-dumper/README.md) tool.

Inputs:

- `original/files/GameAssembly.dll` (via `datasets.gameAssembly`)
- `original/files/<dataDir>/il2cpp_data/Metadata/global-metadata.dat` (`game.dataDir` in [`game.yaml`](../../game.yaml))
- The checked-in `config.json`; the vendor configuration is not modified.

`output/` contains `dump.cs`, `script.json`, `stringliteral.json`, `il2cpp.h`,
`il2cpp.sqlite`, `DummyDll/`, and `extract.log`. Dummy DLLs describe structure,
not recovered method implementations.

`./tools/sfm-tools.sh reconstruct il2cpp-index --input-dir extracted/il2cpp-metadata/output`
builds `il2cpp.sqlite` from `dump.cs`, `script.json`, and `stringliteral.json`
(with FTS5 tables `fts_types`, `fts_script_methods`, `fts_dump_methods`,
`fts_strings`, and `function_ranges` for address lookup) and can be run directly
against an existing `output/` directory.

The recipe uses a private tool copy and checks for nonempty main outputs.
Generated assembly hashes may vary between runs.
