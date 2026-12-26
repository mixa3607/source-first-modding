# BepInEx

Builds the Windows Unity BepInEx runtime (`IL2CPP` or `Mono`, `x64` or `x86`,
selected automatically from `game.scriptingBackend` and `game.architecture`
in [`game.yaml`](../../game.yaml))
from [upstream master](https://github.com/BepInEx/BepInEx/tree/master).
The source submodule records the exact revision; builds never advance it.

## Build

Requires Git and Docker with Buildx. From the repository root:

```sh
./mods/BepInEx--BepInEx/build.sh
```

The build downloads NuGet packages and upstream native/runtime dependencies.
Tool and dependency pins live in the build recipes and source submodule.
No host .NET installation or game files are required.

Existing output is refused. Remove it explicitly before rebuilding.
Source changes or a checkout differing from the recorded submodule revision
are also refused; stage an intentional submodule update before building it.

## Installation

The generated `output/payload/` is a game-root-relative layer defined in
[layer.yaml](layer.yaml). Reference it in a profile after the original game
layer and before plugins that require BepInEx.

Packaging follows upstream's distribution recipe for the active backend and
architecture (`il2cpp` or `mono`, `x64` or `x86`), without building other
runtimes or platforms. The payload
contains the loader, Doorstop configuration, and native/runtime dependencies
(CoreCLR + Dobby on `il2cpp`; Mono preloader on `mono`); it does not contain
generated game interop assemblies or profile-specific settings. Those are
created in the profile when the game runs.

The build verifies compilation and packaging only without launching the game;
verify runtime injection and plugin loading via
[`extracted/bepinex-libs/extract.sh`](../../extracted/bepinex-libs/README.md) or
`./tools/sfm-tools.sh profile run`.
