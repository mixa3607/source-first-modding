# SFM mods

Before building for a game baseline (or after updating BepInEx or Stage 2 polish plans), generate the stripped reference package and `src/Build/Game.props` from the repository root (see [`tools/dotnet/Sfm.Tools/docs/mods.md`](../../tools/dotnet/Sfm.Tools/docs/mods.md)):

```sh
./tools/sfm-tools.sh mods sync
```

Commit `src/Build/Game.props` and `refs/*.nupkg` (or publish the package to a NuGet feed) so fresh clones and CI can build without `original/files/` or `extracted/bepinex-libs/`. Then build, test, and publish from this directory:

```sh
dotnet build src/Sfm.Mods.slnx -c Release
dotnet test src/Sfm.Mods.slnx -c Release
dotnet publish src/Sfm.Mods.slnx -c Release
```

Projects with `IsBepInExTarget=true` consume the single compile-time reference package configured in generated `src/Build/Game.props` (sourced from `refs/*.nupkg` locally, or from a configured NuGet feed when `refs/` is omitted):
- `il2cpp`: targets `net6.0`, defines `SFM_IL2CPP`, and compiles against stripped `interop/` + BepInEx core references.
- `mono`: targets `netstandard2.1`, defines `SFM_MONO`, and compiles against stripped, publicized `Managed/` + BepInEx core references with auto-injected `IgnoresAccessChecksTo`.

These projects publish game-root-relative payloads to `bin/publish/`, and each
installable project provides a `layer.yaml` next to its project file. Published
files go under `BepInEx/plugins/<AssemblyName>/`, preserving asset subpaths.
Select the required `layer.yaml` files as profile layers; publishing does not
install files into a profile or launch the game.

Publish output is disposable: each publish deletes all existing contents of its
destination before writing the replacement. The destination must be a proper
subdirectory of that project's `bin/` directory and must not contain its build
output directory. Do not keep source assets or hand-authored files there.
Ordinary builds and projects without the flag keep their normal behavior.
