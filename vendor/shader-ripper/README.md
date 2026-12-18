# ShaderRipper

[StArraySharp/ShaderRipper](https://github.com/StArraySharp/ShaderRipper)
(Apache-2.0 with GPL-3.0 linking exception), pinned in the `sources/` submodule
(`fetch.sh` owns the exact revision pin).

Requires Bash and Git.

```bash
./vendor/shader-ripper/fetch.sh
```

`fetch.sh` checks out the pinned `sources/` submodule, copies `src/ShaderRipper`
into `install/`, and applies the local patches from `patches/` (keeping
`sources/` clean). Up-to-date installations matching the pinned commit and patch
hash are skipped; local edits inside `sources/` stop the fetch.

Consumed by [`Sfm.AssetRipper`](../../tools/dotnet/Sfm.AssetRipper/README.md) as
a `<ProjectReference>` to decompile Unity shaders during asset export, with DXBC
disassembly delegated to Windows `d3dcompiler_47.dll` via `WslInterop`.

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Re-run `./vendor/shader-ripper/fetch.sh` to refresh `install/`.
