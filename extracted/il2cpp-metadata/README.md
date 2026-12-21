# IL2CPP metadata

```bash
./extracted/il2cpp-metadata/extract.sh
```

Requires `game.scriptingBackend: il2cpp`, `.NET 10 SDK` ([`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/README.md)), and [`vendor/il2cpp-dumper/`](../../vendor/il2cpp-dumper/README.md).

- **Inputs**: `datasets.gameAssembly`, `original/files/<game.dataDir>/il2cpp_data/Metadata/global-metadata.dat`, and checked-in `config.json` (copied into a private temp dir so vendor config is never modified).
- **Output**: `output/` with `dump.cs`, `script.json`, `stringliteral.json`, `il2cpp.h`, `il2cpp.sqlite`, `DummyDll/`, and `extract.log`.

To rebuild only `il2cpp.sqlite` against an existing `output/`:

```bash
./tools/sfm-tools.sh reconstruct il2cpp-index --input-dir extracted/il2cpp-metadata/output
```
