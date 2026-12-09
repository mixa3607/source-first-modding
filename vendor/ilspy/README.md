# ILSpy (`ilspycmd`)

[icsharpcode/ILSpy](https://github.com/icsharpcode/ILSpy), Linux x64 NativeAOT
build of `ICSharpCode.ILSpyCmd` from the `sources/` submodule.

- Ref: `master`.
- Commit: `05c2e753189d770b16059c278acbb794f79bb328`.
- SDK: .NET **11.0.100**, Azure Linux 3.0 NativeAOT image.

Requires Bash, Git, Docker Buildx, and a running Docker daemon. The build needs
network access to GitHub, Microsoft Container Registry, and NuGet feeds
configured in `sources/NuGet.config`.

```bash
./vendor/ilspy/fetch.sh
```

`fetch.sh` checks out the pinned sources and exports the Dockerfile's final
`scratch` stage to `install/` with `buildx --output`. Existing installations are
skipped; local source edits stop the build. No host SDK or compiler is needed.

Entry point: `vendor/ilspy/install/ilspycmd`.

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Keep `.gitmodules` aligned if changing the repository or branch.
SDK and image digest pins live in `Dockerfile`.

Move the old `install/` aside before rebuilding. Regenerate affected datasets
separately after replacing the tool.
