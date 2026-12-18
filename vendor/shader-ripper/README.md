# ShaderRipper

[StArraySharp/ShaderRipper](https://github.com/StArraySharp/ShaderRipper)
(Apache-2.0 with GPL-3.0 linking exception), pinned in the `sources/` submodule
(`fetch.sh` owns the exact revision pin).

Requires Bash, Git, and the `.NET 10` (or `.NET 11`) SDK.

```bash
./vendor/shader-ripper/fetch.sh
```

`fetch.sh` checks out the pinned `sources/` submodule, applies the local patches
from `patches/` in a staging directory (keeping `sources/` clean), and builds
`ShaderRipper.dll` into `install/`. Existing installations are skipped; local
edits inside `sources/` stop the build.

Consumed by [`Sfm.AssetRipper`](../../tools/dotnet/Sfm.AssetRipper/README.md) to
decompile Unity shaders during asset export, with DXBC disassembly delegated to
Windows `d3dcompiler_47.dll` via `WslInterop`.

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Move the old `install/` aside before rebuilding.
