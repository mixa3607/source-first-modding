# Il2CppDumper

The [c01ns/Il2CppDumper](https://github.com/c01ns/Il2CppDumper) fork, Linux x64
self-contained build from the `sources/` submodule.

- Ref: `master`.
- Commit: `a5a1d1ef0c53d60d70b0c9acec8179f3f7472c94`.
- SDK: .NET **8.0.428**, Ubuntu 24.04 image.

Requires Bash, Git, Docker Buildx, and a running Docker daemon. The build needs
network access to GitHub, Microsoft Container Registry, and NuGet.

```bash
./vendor/il2cpp-dumper/fetch.sh
```

`fetch.sh` checks out the pinned sources, applies local patches from `patches/`
inside the build image, and exports the Dockerfile's final `scratch` stage to
`install/` with `buildx --output`. Existing installations are skipped; local
source edits stop the build. No host SDK or runtime is needed.

Entry point: `vendor/il2cpp-dumper/install/Il2CppDumper`.
Keep the complete publication beside the executable, including its runtime.
Extraction: [`extracted/il2cpp-metadata/`](../../extracted/il2cpp-metadata/README.md).

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Keep `.gitmodules` aligned if changing the repository or branch.
SDK and image digest pins live in `Dockerfile`.

Move the old `install/` aside before rebuilding. Regenerate affected datasets
separately after replacing the tool.
