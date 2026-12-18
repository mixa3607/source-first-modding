# Mods

Each directory owns a self-contained unit of development or distribution for
modifying the game, not necessarily one installable mod. It may contain a
source project, a build recipe with upstream sources as a submodule, ready-made
files, or a solution producing several mods.

Name component directories `<author>--<mod-or-project>`. Use the owner of the
distributed variant or fork so that variants from different authors can coexist.

Runtime components such as BepInEx belong here too. Development templates are
not themselves installable mods.

## Ownership and preparation

Keep sources, assets, supplied binaries, preparation recipes, and their results
with their owner. Internal layout, language, and build entry points are local
choices. Ready-made files do not need a build script.

Each component README documents its purpose, prerequisites, preparation command
if needed, independently installable payloads, dependencies, required layer
ordering, and verification status. Record the provenance of supplied binaries.

Disposable build output is ignored; ready-made distribution files may be tracked.
Do not treat all binary files as disposable output.

## Installation contract

A payload is a directory of installable files with paths relative to the game
root. Keep source code, distribution archives, and build intermediates outside
it. A component may provide several payloads so that a profile can select mods
independently even when they share a solution or build.

Payloads may be generated or supplied ready-made. No fixed payload directory
name is required.

Profiles select payloads explicitly as layers and own their composition and
settings. Profile preparation does not build components implicitly; prepare the
selected payloads first. See the
[profile runner](../tools/dotnet/Sfm.Tools/README.md) for layer semantics.

Build and preparation recipes write their results within their owning component,
not into `original/`, `extracted/`, another component, or a profile's game tree.
Do not add hidden installation steps to work around profile composition.

A successful build or profile preparation is not evidence of correct in-game
behavior.
