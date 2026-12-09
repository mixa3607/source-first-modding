# SFM mods

Build from this directory:

```sh
dotnet build src/Sfm.Mods.slnx -c Release
dotnet test src/Sfm.Mods.slnx -c Release
dotnet publish src/Sfm.Mods.slnx -c Release
```

Projects with `IsBepinExTarget=true` publish game-root-relative payloads to
`bin/publish/`, and each installable project provides a `layer.yaml` next to
its project file. Published files go under `BepInEx/plugins/<AssemblyName>/`,
preserving asset subpaths. Select the required `layer.yaml` files as profile
layers; publishing does not install files into a profile or launch the game.

Publish output is disposable: each publish deletes all existing contents of its
destination before writing the replacement. The destination must be a proper
subdirectory of that project's `bin/` directory and must not contain its build
output directory. Do not keep source assets or hand-authored files there.
Ordinary builds and projects without the flag keep their normal behavior.
