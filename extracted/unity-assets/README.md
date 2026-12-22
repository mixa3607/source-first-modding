# Unity assets

```bash
./extracted/unity-assets/extract.sh [--guid-baseline <dir> | --prev <ver>]
```

Requires `.NET 10 SDK`, `.NET 11 SDK`, and fetched [`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md) + [`vendor/shader-ripper/`](../../vendor/shader-ripper/README.md) (invoked via [`tools/sfm-asset-ripper.sh`](../../tools/dotnet/Sfm.AssetRipper/README.md)). Allow ~15 GB disk space for both exports plus temp staging; the managed heap defaults to 6 GiB (`ASSET_RIPPER_GC_HEAP_LIMIT` overrides `DOTNET_GCHeapHardLimit`).

- **Input**: verified `original/files/` baseline (plus optional `--guid-baseline`, `--prev <ver>`, or `datasets.guidBaselineDir`). If an executable `hooks/prepare-input.sh` exists, `extract.sh` invokes it as `hooks/prepare-input.sh <original-files-dir> <staging-dir>` to stage/decrypt game-specific bundles without modifying `original/files/`, and passes `<staging-dir>` to `sfm-asset-ripper.sh`.
- **Outputs**: `output/primary-content/`, `output/unity-project/`, `output/unity-assets.sqlite`, `output/asset-ripper.log`, and `output/unity-index.log`.

To rebuild only `unity-assets.sqlite` against an existing `output/` without re-running AssetRipper:

```bash
./tools/sfm-tools.sh unity index
```
