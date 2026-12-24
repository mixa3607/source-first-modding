# IL2CPP metadata

```bash
./extracted/il2cpp-metadata/extract.sh
```

Requires `game.scriptingBackend: il2cpp`, `.NET 10 SDK`, [`Sfm.Il2Cpp`](../../tools/dotnet/Sfm.Il2Cpp/README.md), and [`vendor/cpp2il/`](../../vendor/cpp2il/README.md) (`LibCpp2IL` sources).

- **Inputs**: `datasets.gameAssembly`, `original/files/<game.dataDir>/il2cpp_data/Metadata/global-metadata.dat`, and `game.unityVersion`.
- **Output**: `output/` with `kuna-metadata.json` (Kuna IL2CPP metadata bundle), `types.h` (C99 struct/enum definitions), `il2cpp.sqlite` (searchable type/field/method/string/range index with FTS5 tables), and `extract.log`.
