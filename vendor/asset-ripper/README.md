# AssetRipper

[AssetRipper/AssetRipper](https://github.com/AssetRipper/AssetRipper), pinned in `sources/` (`fetch.sh` owns the commit pin).

```bash
./vendor/asset-ripper/fetch.sh
```

Stages `sources/Source/` into `install/Source/` and applies [`patches/`](patches/) (refuses dirty `sources/`, skips when commit + patch hash match). Consumed by [`tools/sfm-asset-ripper.sh`](../../tools/dotnet/Sfm.AssetRipper/README.md) and [`extracted/unity-assets/`](../../extracted/unity-assets/README.md).
