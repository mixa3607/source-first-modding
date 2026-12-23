# Mod Reference Assemblies `.nupkg` POC (`pack-refs`)

Experiment verifying whether a single stripped, compile-time-only `.nupkg` generated from `game.yaml` (using `AsmResolver.DotNet`, already a dependency of `Sfm.Tools`) can replace direct references to `original/files/` and `extracted/bepinex-libs/output/` for both `mono` (`netstandard2.1`) and `il2cpp` (`net6.0`) mods — enabling clean builds in GitHub Actions and fresh clones without game files.

## What the POC does

[`PackRefsPoc/`](PackRefsPoc/Program.cs) reads `<repo>/game.yaml` and packs a self-contained NuGet package (`Sfm.GameRefs.<Game>.<SemVer>.nupkg`) with assemblies placed under `ref/netstandard2.1/` (`mono`) or `ref/net6.0/` (`il2cpp`):

- **Inputs**:
  - `mono`: `original/files/<dataDir>/Managed/*.dll` (excluding Mono BCL: `mscorlib`, `netstandard`, `System`, `System.*`, `Mono.*`, `Microsoft.CSharp`, etc.) + whitelisted mod-facing DLLs from `extracted/bepinex-libs/output/core/`.
  - `il2cpp`: `extracted/bepinex-libs/output/interop/*.dll` (excluding `.db` caches and `.txt`) + whitelisted mod-facing DLLs from `extracted/bepinex-libs/output/core/`.
- **Mono publicizer ([`Publicizer.cs`](PackRefsPoc/Publicizer.cs), enabled by default on `mono`, opt-out via `--no-publicize`)**:
  - Publicizes non-compiler-generated types, fields (skipping event/member name collisions like event backing fields), and methods (skipping `Finalize`, `.cctor`, explicit interface implementations, compiler-generated methods, and `override` methods).
  - Auto-injects `[assembly: IgnoresAccessChecksTo("<Assembly>")]` for all publicized assemblies via `buildTransitive/<PackageId>.props` + `buildTransitive/Sfm.IgnoresAccessChecksTo.g.cs`. Detects when an included assembly (`MonoMod.Utils.dll`) already exports `public IgnoresAccessChecksToAttribute` so `CS0436` never triggers.
- **XML docs ([`XmlDocHarvester.cs`](PackRefsPoc/XmlDocHarvester.cs), opt-out via `--no-xml-docs`)**:
  - Copies `extracted/bepinex-libs/output/core/<Assembly>.xml` next to `ref/<tfm>/<Assembly>.dll`.
  - Reads committed Stage 2 polish plans directly from `extracted/polished-cs/plans/<Assembly>/**/*.cs.json` (pure `System.Text.Json`, no materialized `polished-cs/output/` required), reverse-maps any renamed members back to their binary names, maps IL2CPP fields (`F:`) onto Il2CppInterop properties (`P:`), and writes validated CLI XML doc files (`ref/<tfm>/<Assembly>.xml`).
- **Stripping (`AsmResolver.DotNet`)**:
  - Clears all IL/native method bodies (`RVA = 0`), embedded `ManifestResources`, and `DebugData`.
  - Adds `[assembly: System.Runtime.CompilerServices.ReferenceAssembly]`.
  - On `il2cpp` game assemblies, removes `private static` `NativeMethodInfoPtr_*` / `NativeFieldInfoPtr_*` fields and Il2CppInterop diagnostic attributes (`CallerCountAttribute`, `CachedScanResultsAttribute`, `ObfuscatedNameAttribute`).

## Run

```bash
dotnet run --project research/2026-12-23-mod-refs-nupkg/PackRefsPoc -c Release -- \
  /path/to/SFM-Repo --output research/2026-12-23-mod-refs-nupkg/output
```

Optional flags: `--no-bepinex`, `--no-publicize`, `--no-xml-docs`, `--keep-il2cpp-internals`.

## Results across `~/REPOS/**/SFM-*`

| Repository | Backend / TFM | Assemblies | Raw DLLs | Stripped DLLs | Polish plan XML docs matched | `.nupkg` size | Isolated `dotnet publish -c Release` |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| `SFM-HFF-VR` (`Human Fall Flat VR`) | `mono` / `netstandard2.1` | 138 (130 + 8) | 17.94 MB *(34 MB w/ BCL)* | 9.35 MB | 0 *(no plans)* + 4 BepInEx XML | **3.07 MB** | PASS + direct `private`/`internal` field access on `Human` w/ auto `IgnoresAccessChecksTo` PASS |
| `SFM-SFManaka-2nd-pass` (`1.1.3-orig`) | `il2cpp` / `net6.0` | 116 (105 + 11) | 38.58 MB *(55 MB w/ `.db`)* | 9.15 MB | 0 *(plans in `stale/`)* + 4 BepInEx XML | **2.91 MB** | PASS (`Shared`, `ConfigReloader`, `FpsCounter`, `RuntimeMcp`, `TemplateMod`) |
| `SFM-Research` (`SecretFlasherManaka 1.1.3`) | `il2cpp` / `net6.0` | 116 (105 + 11) | 38.58 MB | 9.15 MB | **4,788 / 4,804** (99.7%, 1,171 plans) | **3.14 MB** | — |
| `SFM-Demo-ArcCreate` (`ArcCreate 1.2.68`) | `il2cpp` / `net6.0` | 123 (112 + 11) | 40.82 MB | 9.59 MB | **2,601 / 2,607** (99.8%, 632 plans) | **3.23 MB** | PASS (`Shared`, `ConfigReloader`, `ComposeTweaks`, `TemplateMod`) |
| `SFM-Demo-ChopChop` (`Chop Chop 1.0`) | `il2cpp` / `net6.0` | 103 (92 + 11) | 20.88 MB | 5.44 MB | **1,114 / 1,114** (100%, 341 plans) | **1.89 MB** | PASS (`Shared`, `ConfigReloader`, `ChefFu`, `ChefsWardrobe`, `TemplateMod`) |

### Key observations

- **IL2CPP internal cleanup (`SFM-SFManaka-2nd-pass`):** removing `112,672` `Native*InfoPtr_*` fields and `130,407` noise attributes cuts stripped DLLs from `23.40 MB` to `9.15 MB` and `.nupkg` size from `4.58 MB` to `2.89 MB` (before XML docs).
- **XML docs from `polished-cs/plans/`:** nearly free in `.nupkg` size (+70 KB on ChopChop for 1,114 docs, +140 KB on ArcCreate for 2,601 docs, +230 KB on SFManaka for 4,788 docs), fast (pure JSON), and works even without materialized `polished-cs/output/`.
- **Mono publicizer (`SFM-HFF-VR`):** publicized `3,003` types, `19,126` fields, and `22,486` methods cleanly with zero `CS0433`/`CS0436` collisions; direct access to `Human.localPlayer`, `local.fallTimer`, `local._state`, and `local.groundManager` compiles with `TreatWarningsAsErrors=true` and emits `[assembly: IgnoresAccessChecksTo("Assembly-CSharp")]` automatically.
- **Binary parity (`Sfm.Mods.ChefFu.dll`):** exact same size (`46,080 B`) with 0 byte differences in IL, metadata tables, `#Strings`, `#US`, `#Blob`, or `AssemblyRef` entries vs original `interop/` + `core/` build.
- **Zero reference leakage:** because DLLs and XML docs are packed under `ref/<tfm>/`, `dotnet publish` never copies any reference DLL or XML into `BepInEx/plugins/<AssemblyName>/`.
- **Byte-for-byte deterministic `.nupkg`:** consecutive runs on `SFM-Demo-ChopChop` produce identical SHA-256.

## Open decisions before promotion to `sfm-tools mods pack-refs`

1. **Where `.nupkg` lives:** committed in-repo under e.g. `mods/refs/` (1.9–3.2 MB) vs published to a NuGet feed (GitHub Packages).
2. **Package versioning (SemVer) when `game.yaml` `version` is non-SemVer** (e.g., Steam build ID `"109098311"` or `"1.0"`).
