# UnityExplorer

Builds the [mixa3607 fork](https://github.com/mixa3607/UnityExplorer/tree/master)
for BepInEx Unity (`IL2CPP` CoreCLR or `Mono`, selected automatically from
`game.scriptingBackend` in [`game.yaml`](../../game.yaml)) on the repository's
game baseline.
The source submodule records a revision of master; its nested UniverseLib
submodule records the matching dependency. Builds never advance either pin.

## Build

Requires Git and Docker with Buildx. From the repository root:

```sh
./mods/mixa3607--UnityExplorer/build.sh
```

The build initializes missing source submodules and downloads NuGet packages.
No host .NET installation, game files, or prebuilt BepInEx payload are needed;
compile-time references are supplied by upstream.

Existing output is refused. Remove it explicitly before rebuilding.
Source changes, including nested submodule changes, are refused. Stage an
intentional source-submodule update before building a different revision.

## Installation

Reference [layer.yaml](layer.yaml) in a profile after the
[BepInEx](../BepInEx--BepInEx/README.md) layer.

The payload includes the merged plugin and its matching UniverseLib.
Loader and interop runtime assemblies remain owned by BepInEx, not this layer.
Do not combine it with another UnityExplorer or UniverseLib installation.
Profile-specific settings are not supplied; upstream defaults are unchanged.
See upstream's MCP documentation at `sources/docs/MCP.md` (inside the `sources/` submodule) before enabling its server.

The build verifies compilation and packaging only without launching the game;
verify plugin loading, UI, and MCP behavior live via `./tools/sfm-tools.sh profile run`.
