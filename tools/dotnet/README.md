# .NET Tools (`Sfm.slnx`)

Unified `.NET` solution for the repository's C# CLIs and shared infrastructure:

- [`Sfm.Tools`](Sfm.Tools/README.md) (`net10.0`, wrapper: `./tools/sfm-tools.sh`) — layered configuration, Windows game profiles, IL2CPP/Mono decompilation and reconstruction verification, IL-verified polishing, Unity project bootstrap/repair/shader checks, mod reference packaging, and Git LFS tar archives.
- [`Sfm.Il2Cpp`](Sfm.Il2Cpp/README.md) (`net10.0`, wrapper: `./tools/sfm-il2cpp.sh`) — headless `LibCpp2IL` metadata exporter emitting `kuna-metadata.json`, `types.h`, and `il2cpp.sqlite` in one pass.
- [`Sfm.AssetRipper`](Sfm.AssetRipper/README.md) (`net11.0`, wrapper: `./tools/sfm-asset-ripper.sh`) — headless Linux CLI over [`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md).
- `Sfm.ShaderVerifier` (`net10.0`, copied beside `Sfm.Tools` under `shader-verifier/`) — headless Windows shader oracle (UnityShaderCompiler + DXBC reflection + D3D11 WARP pixel/MRT/depth verification), invoked via Windows `dotnet.exe` from WSL2.
- `Sfm.UnityShaderCompiler` (`net10.0`) — standalone client library for Unity's `UnityShaderCompiler.exe` IPC protocol.
- `Sfm.Common` (`net10.0`) — shared CLI setup, layered YAML configuration, serialization, safe path/file helpers, and WSL↔Windows interop.
- `Sfm.Tools.Tests` & `Sfm.ShaderVerifier.Tests` (`net10.0`) — invariant, safety, and WSL↔Windows integration test suites.

## Verification

Requires `.NET 10 SDK`, `.NET 11 SDK`, fetched [`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md), and initialized [`vendor/cpp2il/`](../../vendor/cpp2il/README.md) (`LibCpp2IL`) submodule. Running `WslInterop` shader tests without `--no-wsl` also requires Windows `.NET 10` runtime (`dotnet.exe`) and a configured `unityProject.unityExe` in `game.local.yaml`:

```bash
./tools/check.sh dotnet jb
```
