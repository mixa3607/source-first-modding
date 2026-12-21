# .NET Tools (`Sfm.slnx`)

Unified `.NET` solution for the repository's C# CLIs and shared infrastructure:

- [`Sfm.Tools`](Sfm.Tools/README.md) (`net10.0`, wrapper: `./tools/sfm-tools.sh`) — layered configuration, Windows game profiles, IL2CPP/Mono decompilation and reconstruction verification, IL-verified polishing, Unity project bootstrap/repair, and Git LFS tar archives.
- [`Sfm.AssetRipper`](Sfm.AssetRipper/README.md) (`net11.0`, wrapper: `./tools/sfm-asset-ripper.sh`) — headless Linux CLI over [`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md) and [`vendor/shader-ripper/`](../../vendor/shader-ripper/README.md).
- `Sfm.D3DDisassembler` (`net472`) — Windows helper delegating DXBC disassembly to `d3dcompiler_47.dll` for `Sfm.AssetRipper`.
- `Sfm.Common` (`net10.0`) — shared CLI setup, layered YAML configuration, serialization, safe path/file helpers, and WSL↔Windows interop.
- `Sfm.Tools.Tests` (`net10.0`) — invariant and safety test suite.

## Verification

Requires `.NET 10 SDK`, `.NET 11 SDK`, and fetched [`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md) + [`vendor/shader-ripper/`](../../vendor/shader-ripper/README.md):

```bash
./tools/check.sh dotnet jb
```
