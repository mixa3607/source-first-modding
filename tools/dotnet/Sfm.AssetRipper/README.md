# Sfm.AssetRipper

Headless Linux CLI wrapper around the patched [`vendor/asset-ripper/`](../../../vendor/asset-ripper/README.md) and [`vendor/shader-ripper/`](../../../vendor/shader-ripper/README.md) libraries. Replaces the local HTTP/Web GUI automation previously used for Unity asset extraction and owns the repository's `ExportHandler` pipeline modifiers (`asset-deduplication`, `deterministic-guids`, `legacy-fonts`, `rgbm-lightmap`, `sprite-package`, `urp-project-settings`, and opt-in `shader-ripper`).

## Usage

Run via the build-on-demand wrapper from the repository root:

```bash
./tools/sfm-asset-ripper.sh export \
  --input original/files \
  --primary-content /path/to/primary-content \
  --unity-project /path/to/unity-project \
  --guid-baseline /path/to/previous-unity-project \
  --log-file /path/to/asset-ripper.log
```

- Structured JSON command results are written to `stdout` (or to `--output` / `-o`).
- Diagnostic logs and CLI help/errors go to `stderr`. Use `--log-level` / `-l` to adjust verbosity (default: `Information`).
- `--guid-baseline` is optional; when provided, live `.meta` GUIDs from the previous Unity project are carried over. Otherwise, original developer GUIDs from any `StreamingAssets/aa/catalog*.json` under `--input` are preserved automatically, with deterministic hashes for all remaining assets.
- `--decompile-shaders` is optional (off by default); when enabled, shaders are decompiled via ShaderRipper instead of exporting `DummyShader` stubs.
- Requires `.NET 11 SDK` and prepared [`vendor/asset-ripper/`](../../../vendor/asset-ripper/README.md) (`./vendor/asset-ripper/fetch.sh`) and [`vendor/shader-ripper/`](../../../vendor/shader-ripper/README.md) (`./vendor/shader-ripper/fetch.sh`).

## Verification

```bash
dotnet build tools/dotnet/Sfm.slnx -c Release
jb inspectcode --no-build --properties=Configuration=Release --severity=WARNING --project="Sfm.*" --format=Text --output=- tools/dotnet/Sfm.slnx
```
