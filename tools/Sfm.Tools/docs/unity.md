# `unity` — Unity GUID rebinding and log parsing

In-place Unity YAML GUID rebinding and compiler log diagnostics. C# 9.0 syntax lowering lives under [`lower`](lower.md).

## Commands

### `unity rebind`

Rewrites Unity YAML asset references (`.unity`, `.prefab`, `.asset`, `.controller`, `.mat`, `.anim`, `.overrideController`) in-place inside `<project>/Assets`:

- Precompiled DLL `MonoScript` references (`{fileID: MD4(115, ns, type), guid: <dllGuid>, type: 3}`) to `.cs` script GUIDs (`{fileID: 11500000, guid: <csGuid>, type: 3}`), indexing top-level C# classes via Roslyn from `--source-dir` (defaults to `<project>/Assets` and `<project>/Library/PackageCache`, plus `--unity-data` `BuiltInPackages` when specified).
- Dummy `.shader` and ComputeShader `.asset` GUIDs to real `.shader` / `.compute` assets when `--dummy-shader-dir` or `--dummy-compute-dir` is passed.

```sh
./tools/sfm-tools.sh unity rebind \
  --project /path/to/unity-project \
  --dll-meta /path/to/unity-project/Assets/Plugins/SomePlugin.dll.meta \
  --dry-run --fail-on-unresolved
```

Use `--dry-run` to inspect the JSON summary and any unresolved samples before writing to disk.

### `unity parse-log`

Summarizes C# compiler errors and warnings from a Unity Editor batch-compile log file.

```sh
./tools/sfm-tools.sh unity parse-log --log /path/to/batch-compile.log
```
