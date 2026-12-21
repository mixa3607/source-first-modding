# Sfm.AssetRipper

Headless Linux CLI wrapper around patched [`vendor/asset-ripper/`](../../../vendor/asset-ripper/README.md) and [`vendor/shader-ripper/`](../../../vendor/shader-ripper/README.md), owning the repository's `ExportHandler` pipeline modifiers (`Pipeline/PipelineServiceRegistration.cs`).

## Usage

```bash
./tools/sfm-asset-ripper.sh export \
  --input original/files \
  --primary-content /path/to/primary-content \
  --unity-project /path/to/unity-project \
  [--guid-baseline /path/to/previous-unity-project] \
  [--decompile-shaders] \
  [--overwrite] \
  [--log-file /path/to/asset-ripper.log] \
  [-o <path>]
```

- Structured JSON results go to `stdout` (or `--output` / `-o`); diagnostics go to `stderr` (`--log-level` / `-l`, default `Information`).
- `--guid-baseline` carries over live `.meta` GUIDs from a previous Unity project; otherwise original Addressables `StreamingAssets/aa/catalog*.json` GUIDs under `--input` are preserved automatically and remaining assets get deterministic hashes.
- `--decompile-shaders` (off by default) decompiles shaders via ShaderRipper instead of exporting `DummyShader` stubs.
- `--overwrite` clears existing non-empty output directories before exporting.
- Requires `.NET 11 SDK` and fetched [`vendor/asset-ripper/`](../../../vendor/asset-ripper/README.md) + [`vendor/shader-ripper/`](../../../vendor/shader-ripper/README.md). Verify changes with `./tools/check.sh dotnet jb`.
