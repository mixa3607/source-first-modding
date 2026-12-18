# `lower` — C# syntax lowering

Rewrites modern reconstructed/polished C# syntax into a target Unity-compatible C# language version by running feature passes introduced after `--lang-version` while preserving comments and XML documentation, and verifies target-version parsing (plus optional whole-assembly compilation against `--dummy-dll-dir`).

Used by [`extracted/lowered-cs/`](../../../../extracted/lowered-cs/README.md).

## Command

```sh
./tools/sfm-tools.sh lower \
  --input extracted/polished-cs/output/Assembly-CSharp \
  --output extracted/lowered-cs/output/Assembly-CSharp \
  --lang-version 8.0 \
  --assembly-name Assembly-CSharp \
  --dummy-dll-dir extracted/il2cpp-metadata/output/DummyDll
```

- `--input` (required) — source directory containing `.cs` files (`bin/`, `obj/`, and dot-directories are skipped).
- `--output` (required) — destination directory for lowered `.cs` files.
- `--lang-version` (required) — explicit target C# language version (for example `8.0` or `9.0`).
- `--assembly-name` (optional) — target assembly name without `.dll` (skipped when loading `--dummy-dll-dir` references; defaults to `Assembly-CSharp`).
- `--dummy-dll-dir` (optional) — IL2CPP `DummyDll` or Mono `Managed` directory for whole-assembly semantic compilation check under `--lang-version`.

## Exit codes

- `0` — lowering succeeded with zero syntax and semantic compile errors.
- `1` — lowering completed with target-version syntax or semantic compile errors.
- `2` — invalid arguments or IO/startup error.
