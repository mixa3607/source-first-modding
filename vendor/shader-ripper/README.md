# ShaderRipper

[StArraySharp/ShaderRipper](https://github.com/StArraySharp/ShaderRipper) (Apache-2.0 with GPL-3.0 linking exception), pinned in `sources/` (`fetch.sh` owns the commit pin).

```bash
./vendor/shader-ripper/fetch.sh
```

Stages `sources/src/ShaderRipper` into `install/` and applies [`patches/`](patches/) (refuses dirty `sources/`, skips when commit + patch hash match). Consumed by [`Sfm.AssetRipper`](../../tools/dotnet/Sfm.AssetRipper/README.md), with DXBC disassembly delegated to Windows `d3dcompiler_47.dll` via `WslInterop`.
