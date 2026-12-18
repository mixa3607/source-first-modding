# Sfm.AssetRipper

Headless Linux CLI wrapper around the pinned [`vendor/asset-ripper/sources/`](../../../vendor/asset-ripper/README.md) and [`vendor/shader-ripper/`](../../../vendor/shader-ripper/README.md) libraries. Replaces the local HTTP/Web GUI automation previously used for Unity asset extraction and owns the repository's `ExportHandler` pipeline modifiers (`audio-quality`, `rgbm-lightmap`, `sprite-package`, `shader-ripper`).

## Usage

Run via the build-on-demand wrapper from the repository root:

```bash
./tools/sfm-asset-ripper.sh export \
  --input original/files \
  --primary-content /path/to/primary-content \
  --unity-project /path/to/unity-project \
  --log-file /path/to/asset-ripper.log
```

- Structured JSON command results are written to `stdout` (or to `--output` / `-o`).
- Diagnostic logs and CLI help/errors go to `stderr`. Use `--log-level` / `-l` to adjust verbosity (default: `Information`).
- Requires `.NET 11 SDK`, an initialized `vendor/asset-ripper/sources/` submodule, and prepared [`vendor/shader-ripper/`](../../../vendor/shader-ripper/README.md) (`./vendor/shader-ripper/fetch.sh`).

## Verification

```bash
dotnet build tools/dotnet/Sfm.slnx -c Release -p:ShouldUnsetParentConfigurationAndPlatform=false
jb inspectcode --no-build --properties=Configuration=Release --severity=WARNING --format=Text --output=- tools/dotnet/Sfm.slnx
```
