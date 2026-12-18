# AssetRipper

[AssetRipper/AssetRipper](https://github.com/AssetRipper/AssetRipper), pinned
in the `sources/` submodule (`fetch.sh` owns the exact revision pin).

Requires Bash and Git.

```bash
./vendor/asset-ripper/fetch.sh
```

`fetch.sh` initializes and checks out the pinned `sources/` submodule; local
edits inside `sources/` stop the fetch.

CLI entry point: [`tools/sfm-asset-ripper.sh`](../../tools/dotnet/Sfm.AssetRipper/README.md)
(builds directly against `sources/`).
Extraction: [`extracted/unity-assets/`](../../extracted/unity-assets/README.md).

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Keep `.gitmodules` aligned if changing the repository or branch.
Regenerate affected datasets separately after updating the pin.
