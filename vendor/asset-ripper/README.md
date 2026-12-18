# AssetRipper

[AssetRipper/AssetRipper](https://github.com/AssetRipper/AssetRipper), pinned
in the `sources/` submodule (`fetch.sh` owns the exact revision pin).

Requires Bash, Git, and `tar`.

```bash
./vendor/asset-ripper/fetch.sh
```

`fetch.sh` initializes the pinned `sources/` submodule, copies `Source/` into
`install/Source/`, and applies [`patches/`](patches/). Local edits inside
`sources/` stop the fetch.

CLI entry point: [`tools/sfm-asset-ripper.sh`](../../tools/dotnet/Sfm.AssetRipper/README.md)
(builds directly against `install/Source/`).
Extraction: [`extracted/unity-assets/`](../../extracted/unity-assets/README.md).

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Keep `.gitmodules` aligned if changing the repository or branch.
Refresh [`patches/`](patches/) if upstream changes conflict, then rerun
`./vendor/asset-ripper/fetch.sh`.
