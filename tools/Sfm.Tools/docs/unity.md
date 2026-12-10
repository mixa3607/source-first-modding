# `unity` — Unity reverse-engineering and project repair

In-place Unity YAML GUID rebinding, SerializeReference repair, Addressables catalog decoding, DXBC/HLSL shader extraction, and compiler log diagnostics. C# syntax lowering lives under [`lower`](lower.md).

## Commands

### `unity rebind`

Rewrites Unity YAML asset references in-place inside `<project>/Assets`:

- Precompiled DLL `MonoScript` references (`{fileID: MD4(115, ns, type), guid: <dllGuid>, type: 3}`) to `.cs` script GUIDs (`{fileID: 11500000, guid: <csGuid>, type: 3}`), indexing top-level C# classes via Roslyn from `--source-dir` (defaults to `<project>/Assets` and `<project>/Library/PackageCache`, plus `--unity-data` `BuiltInPackages` when specified).
- Dummy `.shader` and ComputeShader `.asset` GUIDs to real `.shader` / `.compute` assets when `--dummy-shader-dir` or `--dummy-compute-dir` is passed.
- Duplicate AssetRipper `DummyShader` `.shader` files sharing the same `Shader "Name"` when `--dedup-dummy-shaders` is passed (remaps references to one canonical file and deletes duplicates when not `--dry-run`).

```sh
./tools/sfm-tools.sh unity rebind \
  --project /path/to/unity-project \
  --dll-meta /path/to/unity-project/Assets/Plugins/SomePlugin.dll.meta \
  --dedup-dummy-shaders \
  --dry-run --fail-on-unresolved
```

### `unity extract-shaders`

Decompresses Unity LZ4 shader blobs from `unity-assets.sqlite` + `primary-content` JSON dumps, parses VS/PS `ShaderSubProgram` parameter layouts, detects co-occurring pass keywords for `#pragma multi_compile` splitting, and optionally invokes 3Dmigoto (`cmd_Decompiler.exe`) to emit `*.3dmigoto.hlsl` and symbol-annotated `*.annotated.hlsl`.

```sh
./tools/sfm-tools.sh unity extract-shaders \
  --unity-db extracted/unity-assets/output/unity-assets.sqlite \
  --primary-root extracted/unity-assets/output \
  --out-dir /tmp/extracted-shaders \
  --name-prefix "Custom/" --name-prefix "Shader Graphs/"
```

### `unity fix-serialize-refs`

Converts Unity 2021.2+ `RefIds:` / `- rid: N` blocks inside `references: version: 1` YAML assets (`.asset`, `.prefab`, `.unity`) into Unity 2020.3 native 8-hex-digit keys and removes empty `RefIds: []`. Idempotent.

```sh
./tools/sfm-tools.sh unity fix-serialize-refs --project /path/to/unity-project --dry-run
```

### `unity decode-addressables`

Decodes an Addressables `catalog.json` into a JSON manifest (`localizationSettingsPath`, `entries`) matched against `<project>/Assets` (including `.wav`/`.mp3` to `.ogg` fallback) and optionally remaps catalog GUID string references (`m_AssetGUID`, `_guid`, `m_TableCollectionName`, `m_TableCollectionNameGuidString`) to new `.meta` GUIDs via `--remap-guids`.

```sh
./tools/sfm-tools.sh unity decode-addressables \
  --catalog original/files/MyGame_Data/StreamingAssets/aa/catalog.json \
  --project /path/to/unity-project \
  --out-manifest /tmp/addressables-manifest.json \
  --remap-guids --dry-run
```

### `unity parse-log`

Summarizes C# compiler errors and warnings from a Unity Editor batch-compile log file.

```sh
./tools/sfm-tools.sh unity parse-log --log /path/to/batch-compile.log
```
