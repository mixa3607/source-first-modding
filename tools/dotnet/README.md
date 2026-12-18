# .NET Tools (`Sfm.slnx`)

Unified `.NET` solution for the repository's C# CLIs and shared infrastructure:

- [`Sfm.Tools`](Sfm.Tools/README.md) (`net10.0`, wrapper: `./tools/sfm-tools.sh`) — layered configuration, Windows game profiles, IL2CPP/Mono reconstruction verification, IL-verified polishing, C# syntax lowering, Unity project bootstrap/repair, and Git LFS tar archives.
- [`Sfm.AssetRipper`](Sfm.AssetRipper/README.md) (`net11.0`, wrapper: `./tools/sfm-asset-ripper.sh`) — headless Linux CLI over [`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md) and [`vendor/shader-ripper/`](../../vendor/shader-ripper/README.md).
- `Sfm.Common` (`net10.0`) — shared CLI contract (`CliApplication`, `CommandExecution`, `CommandExtensions`), layered configuration (`IRepoConfigService`), serialization, safe path/file helpers (`PathSafety`, `FileOps`), and WSL↔Windows execution (`WslInterop`).
- `Sfm.Tools.Tests` (`net10.0`) — invariant and safety test suite.

## Build, inspect, and test

Requires `.NET 10 SDK`, `.NET 11 SDK`, initialized [`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md), and built [`vendor/shader-ripper/`](../../vendor/shader-ripper/README.md):

```bash
dotnet build tools/dotnet/Sfm.slnx -c Release
jb inspectcode --no-build --severity=WARNING --format=Text --output=- tools/dotnet/Sfm.slnx
dotnet run --project tools/dotnet/Sfm.Tools.Tests
```
