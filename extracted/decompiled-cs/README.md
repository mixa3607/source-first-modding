# Decompiled C#

Run from the repository root:

```bash
./extracted/decompiled-cs/extract.sh
```

Requires Bash and:

- [`vendor/ilspy/`](../../vendor/ilspy/README.md) (`ilspycmd`)
- [`extracted/cpp2il/`](../cpp2il/README.md)
- [`extracted/bepinex-libs/`](../bepinex-libs/README.md)

Inputs: `../cpp2il/output/*.dll` and `../bepinex-libs/output/interop/*.dll`.

After updating Cpp2IL or its IDA database, regenerate the recovered IL first,
then rerun this recipe with the new assemblies.

Outputs:

- `output/cpp2il/<Assembly>/` — C# projects decompiled from Cpp2IL recovered IL
  (game logic and method bodies).
- `output/bepinex-interop/<Assembly>/` — C# projects decompiled from
  Il2CppInterop proxies (mod-facing signatures and types).
- `output/extract.log` — per-assembly `ilspycmd` output, including methods that
  fell back to inline decompilation error comments under
  `--ignore-decompilation-errors`.

Decompiled Cpp2IL bodies inherit Cpp2IL recovery artifacts and occasional
decompilation errors; verify uncertain native behavior against
`original/files/GameAssembly.dll`.
