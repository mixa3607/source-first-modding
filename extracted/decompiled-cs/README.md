# Decompiled C#

Run from the repository root:

```bash
./extracted/decompiled-cs/extract.sh
```

Requires Bash, .NET 10 SDK ([`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/README.md) with embedded `ICSharpCode.Decompiler`), and:

- On `game.scriptingBackend: il2cpp`: [`extracted/cpp2il/`](../cpp2il/README.md) (`../cpp2il/output/*.dll`) and [`extracted/bepinex-libs/`](../bepinex-libs/README.md) (`../bepinex-libs/output/interop/*.dll`).
- On `game.scriptingBackend: mono`: `datasets.managedDir` (`original/files/<dataDir>/Managed/*.dll`).

Outputs:

- `output/cpp2il/<Assembly>/` (`il2cpp`) — C# projects decompiled from Cpp2IL recovered IL (game logic and method bodies).
- `output/bepinex-interop/<Assembly>/` (`il2cpp`) — C# projects decompiled from Il2CppInterop proxies (mod-facing signatures and types).
- `output/managed/<Assembly>/` (`mono`) — C# projects decompiled directly from the game's original managed assemblies.
- `output/extract.log` — per-assembly `sfm-tools reconstruct decompile` summary, including inline decompilation error counts at `game.langVersion`.

On `il2cpp`, decompiled Cpp2IL bodies inherit Cpp2IL recovery artifacts and occasional decompilation errors; verify uncertain native behavior against `original/files/GameAssembly.dll`.
