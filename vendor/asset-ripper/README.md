# AssetRipper

[AssetRipper/AssetRipper](https://github.com/AssetRipper/AssetRipper), Linux x64
NativeAOT build from the `sources/` submodule.

- Ref: `master`.
- Commit: `a93dccc46f02ad3c2aa86d211879fc744408798b`.
- SDK: .NET **11.0.100**, Azure Linux 3.0 NativeAOT image.

Requires Bash, Git, Docker Buildx, and a running Docker daemon. The build needs
network access to GitHub, Microsoft Container Registry, and NuGet feeds,
including `nuget.samboy.dev`.

```bash
./vendor/asset-ripper/fetch.sh
```

`fetch.sh` checks out the pinned sources and exports the Dockerfile's final
`scratch` stage to `install/` with `buildx --output`. Existing installations are
skipped; local source edits stop the build. No host SDK or compiler is needed.

Entry point: `vendor/asset-ripper/install/AssetRipper.GUI.Free`.
Extraction: [`extracted/unity-assets/`](../../extracted/unity-assets/README.md).

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Keep `.gitmodules` aligned if changing the repository or branch.
SDK and image digest pins live in `Dockerfile`.

Move the old `install/` aside before rebuilding. Regenerate affected datasets
separately after replacing the tool.
