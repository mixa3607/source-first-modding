# Mod Reference Assemblies `.nupkg` POC (`pack-refs`)

Experiment verifying whether a single stripped, compile-time-only `.nupkg` generated from `game.yaml` (using `AsmResolver.DotNet`, already a dependency of `Sfm.Tools`) can replace direct references to `original/files/` and `extracted/bepinex-libs/output/` for both `mono` (`netstandard2.1`) and `il2cpp` (`net6.0`) mods — enabling clean builds in GitHub Actions and fresh clones without game files.

## What the POC does

[`PackRefsPoc/`](PackRefsPoc/Program.cs) reads `<repo>/game.yaml` and packs a self-contained NuGet package (`Sfm.GameRefs.<Game>.<SemVer>.nupkg`) with assemblies placed under `ref/netstandard2.1/` (`mono`) or `ref/net6.0/` (`il2cpp`):

- **Inputs**:
  - `mono`: `original/files/<dataDir>/Managed/*.dll` (excluding Mono BCL: `mscorlib`, `netstandard`, `System`, `System.*`, `Mono.*`, `Microsoft.CSharp`, etc.) + whitelisted mod-facing DLLs from `extracted/bepinex-libs/output/core/`.
  - `il2cpp`: `extracted/bepinex-libs/output/interop/*.dll` (excluding `.db` caches and `.txt`) + whitelisted mod-facing DLLs from `extracted/bepinex-libs/output/core/`.
- **Stripping (`AsmResolver.DotNet`)**:
  - Clears all IL/native method bodies (`RVA = 0`), embedded `ManifestResources`, and `DebugData`.
  - Adds `[assembly: System.Runtime.CompilerServices.ReferenceAssembly]`.
  - On `il2cpp` game assemblies, removes `private static` `NativeMethodInfoPtr_*` / `NativeFieldInfoPtr_*` fields and Il2CppInterop diagnostic attributes (`CallerCountAttribute`, `CachedScanResultsAttribute`, `ObfuscatedNameAttribute`).
  - Preserves `Constant` values, `struct` fields, and assembly versions.

## Run

```bash
dotnet run --project research/2026-12-23-mod-refs-nupkg/PackRefsPoc -c Release -- \
  /path/to/SFM-Repo --output research/2026-12-23-mod-refs-nupkg/output
```

Optional comparison flags: `--no-bepinex`, `--keep-il2cpp-internals`.

## Results across `~/REPOS/**/SFM-*`

| Repository | Backend / TFM | Assemblies (game + BepInEx) | Raw input DLLs | Stripped DLLs | `.nupkg` size | Isolated `dotnet publish -c Release` |
| --- | --- | --- | ---: | ---: | ---: | --- |
| `SFM-HFF-VR` (`Human Fall Flat VR`) | `mono` / `netstandard2.1` | 138 (130 + 8) | 17.94 MB *(34 MB w/ BCL)* | 9.35 MB | **3.06 MB** | PASS (0 errors, 0 leaked DLLs + `Assembly-CSharp` `Human` smoke mod PASS) |
| `SFM-SFManaka-2nd-pass` (`SecretFlasherManaka`) | `il2cpp` / `net6.0` | 116 (105 + 11) | 38.58 MB *(55 MB w/ `.db`)* | 9.15 MB | **2.89 MB** | PASS (`Shared`, `ConfigReloader`, `FpsCounter`, `RuntimeMcp`, `TemplateMod`) |
| `SFM-Demo-ArcCreate` (`ArcCreate`) | `il2cpp` / `net6.0` | 123 (112 + 11) | 40.82 MB | 9.59 MB | **3.09 MB** | PASS (`Shared`, `ConfigReloader`, `ComposeTweaks`, `TemplateMod`) |
| `SFM-Demo-ChopChop` (`Chop Chop`) | `il2cpp` / `net6.0` | 103 (92 + 11) | 20.88 MB | 5.44 MB | **1.82 MB** | PASS (`Shared`, `ConfigReloader`, `ChefFu`, `ChefsWardrobe`, `TemplateMod`) |

### A/B observations

- **IL2CPP internal cleanup (`SFM-SFManaka-2nd-pass`):** removing `112,672` `Native*InfoPtr_*` fields and `130,407` noise attributes cuts stripped DLLs from `23.40 MB` to `9.15 MB` and `.nupkg` size from `4.58 MB` to **`2.89 MB`**.
- **Bundling BepInEx core DLLs:** adds only `0.14 MB` on Mono (`2.92 MB` -> `3.06 MB`) and `0.20 MB` on IL2CPP (`2.69 MB` -> `2.89 MB`), while making mod builds 100% independent of `extracted/bepinex-libs/output` and `nuget.bepinex.dev`.
- **Binary parity (`Sfm.Mods.ChefFu.dll`):** compiling against `Sfm.GameRefs.ChopChop.1.0.0.nupkg` vs the original `interop/` + `core/` produced the exact same size (`46,080 B`) with 0 byte differences in IL, metadata tables, `#Strings`, `#US`, `#Blob`, or `AssemblyRef` entries (only PE timestamp, MVID, and CodeView PDB path differed due to build directory path).
- **Zero reference leakage:** because DLLs are packed under `ref/<tfm>/`, `dotnet publish` never copies any game or BepInEx DLL into `BepInEx/plugins/<AssemblyName>/`.
- **No type collisions (`CS0433`):** referencing all 103–138 stripped assemblies automatically via a single `<PackageReference>` compiled cleanly across all 4 solutions with `TreatWarningsAsErrors=true` and `EnforceCodeStyleInBuild=true` — removing the need to maintain per-csproj `<BepInExGameReference>` / `<BepInExCoreReference>` lists.
- **Byte-for-byte deterministic `.nupkg`:** consecutive runs on `SFM-Demo-ChopChop` produce identical SHA-256 (`3ed386e465b4...`).

## Open decisions before promotion to `sfm-tools mods pack-refs`

1. **Where `.nupkg` lives:** committed in-repo under e.g. `mods/refs/` (1.8–3.1 MB, well below the 50 MB threshold — keep in mind EULA/DMCA considerations for public repos) vs published to a private/public NuGet feed (GitHub Packages) and referenced via `NuGet.Config`.
2. **Mono publicizing (`--publicize`):** if Mono mods need direct access to `private`/`internal` game members without `AccessTools`, add an optional publicize mode + `IgnoresAccessChecksTo` generation.
3. **SemVer normalization for non-SemVer game versions:** e.g., `SFM-HFF-VR` uses Steam build ID `"109098311"` in `game.yaml`, mapped here to `0.0.109098311` (or `1.0.0-b109098311`).
4. **Optional XML docs:** copying `BepInEx.*.xml` alongside `ref/<tfm>/` (~30 KB compressed) preserves IDE IntelliSense docs for BepInEx APIs.
