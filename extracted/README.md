# Extracted data

Each dataset owns its recipe (`extract.sh`) and writes generated files only under its `output/` directory. Outputs are not edited by hand.

| Dataset | Recipe | Inputs | Producer |
| --- | --- | --- | --- |
| [IL2CPP metadata](il2cpp-metadata/README.md) | `il2cpp-metadata/extract.sh` | `original/files/` (`il2cpp` only) | [`sfm-il2cpp`](../tools/dotnet/Sfm.Il2Cpp/README.md) (`LibCpp2IL`) |
| [Recovered IL](cpp2il/README.md) | `cpp2il/extract.sh` | `original/files/`, `il2cpp-metadata/output/` (`il2cpp` only) | [Kuna](../vendor/kuna/README.md) + [Cpp2IL](../vendor/cpp2il/README.md) |
| [Unity assets](unity-assets/README.md) | `unity-assets/extract.sh` | `original/files/` | [`sfm-asset-ripper`](../tools/dotnet/Sfm.AssetRipper/README.md) ([AssetRipper](../vendor/asset-ripper/README.md)) + [`sfm-tools unity index`](../tools/dotnet/Sfm.Tools/docs/unity.md) |
| [BepInEx libraries](bepinex-libs/README.md) | `bepinex-libs/extract.sh` | `original/layer.yaml`, `mods/BepInEx--BepInEx/` | [BepInEx](../mods/BepInEx--BepInEx/README.md) |
| [Decompiled C#](decompiled-cs/README.md) | `decompiled-cs/extract.sh` | `cpp2il/output/` + `bepinex-libs/output/` (`il2cpp`), or `datasets.managedDir` (`mono`) | [`sfm-tools reconstruct decompile`](../tools/dotnet/Sfm.Tools/docs/reconstruct.md) |
| [Reconstructed C#](reconstructed-cs/README.md) | `reconstructed-cs/extract.sh` | `decompiled-cs/output/`, committed `overrides/` | [class-reconstruct](../tools/deno/class-reconstruct/README.md) (unstable; optional passthrough when `overrides/` is empty) |
| [Polished C#](polished-cs/README.md) | `polished-cs/extract.sh` | `reconstructed-cs/output/`, committed `plans/` | [class-polish](../tools/deno/class-polish/README.md) (unstable; optional passthrough when `plans/` is empty) |
| [Reconstructed shaders](reconstructed-shaders/README.md) | — (direct `overrides/`) | `unity-assets/output/`, committed `overrides/*.{shader,json}` | [shader-reconstruct](../tools/deno/shader-reconstruct/README.md) (unstable; overlaid in `sfm-tools unity bootstrap`) |

```mermaid
flowchart LR
    original["original/files"] --> il2cpp["il2cpp-metadata (il2cpp)"]
    original --> cpp2il["cpp2il (il2cpp)"]
    original -. "Managed/*.dll (mono)" .-> decompiled
    original --> assets["unity-assets"]
    original --> bepinex["bepinex-libs"]
    bepinexMod["mods/BepInEx--BepInEx"] --> bepinex

    sfmIl2cpp["tools/dotnet/Sfm.Il2Cpp"] -.-> il2cpp
    kunaTool["vendor/kuna"] -.-> cpp2il
    cpp2ilTool["vendor/cpp2il"] -.-> cpp2il
    assetRipper["vendor/asset-ripper"] -.-> assets
    sfmTools["tools/dotnet/Sfm.Tools"] -.-> decompiled["decompiled-cs"]
    reconstructTool["tools/deno/class-reconstruct"] -.-> reconstructed["reconstructed-cs"]
    polishTool["tools/deno/class-polish"] -.-> polished["polished-cs"]
    shaderTool["tools/deno/shader-reconstruct"] -.-> shaders["reconstructed-shaders"]

    cpp2il --> decompiled
    bepinex --> decompiled
    decompiled --> reconstructed
    reconstructed --> polished
    assets --> shaders
    il2cpp --> cpp2il
```

Recipes verify the baseline and refuse to overwrite existing `output/`.
Move old output aside before regenerating with a replacement tool.
Failed runs retain their `.extract.*/` directory and logs for diagnosis.
