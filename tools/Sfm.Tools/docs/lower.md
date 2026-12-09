# `lower` — C# 10–14 to C# 9.0 syntax lowering

Rewrites modern reconstructed/polished C# syntax (file-scoped namespaces, primary constructors, trivial C# 14 `field` auto-properties) into Unity-compatible C# 9.0 while preserving comments and XML documentation, and verifies C# 9.0 parsing (plus optional whole-assembly compilation against `--dummy-dll-dir`).

Used by [`extracted/lowered-cs/`](../../../extracted/lowered-cs/README.md).

## Command

```sh
./tools/sfm-tools.sh lower \
  --input extracted/polished-cs/output/Assembly-CSharp \
  --output extracted/lowered-cs/output/Assembly-CSharp \
  --assembly-name Assembly-CSharp \
  --dummy-dll-dir extracted/il2cpp-metadata/output/DummyDll
```

- `--input` (required) — source directory containing `.cs` files (`bin/`, `obj/`, and dot-directories are skipped).
- `--output` (required) — destination directory for lowered C# 9.0 `.cs` files.
- `--assembly-name` (optional) — target assembly name without `.dll` (skipped when loading `--dummy-dll-dir` references; defaults to `Assembly-CSharp`).
- `--dummy-dll-dir` (optional) — IL2CPP `DummyDll` directory for whole-assembly semantic compilation check under C# 9.0.
