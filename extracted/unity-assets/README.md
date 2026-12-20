# Unity assets

Run from the repository root:

```bash
./extracted/unity-assets/extract.sh [--guid-baseline <dir> | --prev <ver>]
```

Requires Bash, .NET 10 SDK ([`Sfm.Tools`](../../tools/dotnet/Sfm.Tools/README.md)), .NET 11 SDK, and the initialized
[`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md) and
[`vendor/shader-ripper/`](../../vendor/shader-ripper/README.md) vendor trees (invoked via
[`tools/sfm-asset-ripper.sh`](../../tools/dotnet/Sfm.AssetRipper/README.md)).
Allow roughly 15 GB for both exports and additional space for temporary files.
The managed heap is capped at 6 GiB; native allocations need additional RAM.

Input: the verified `original/files/` baseline.

Outputs:

- `output/primary-content/` — direct asset exports, assemblies, and scripts.
- `output/unity-project/` — reconstructed Unity project and auxiliary files.
- `output/unity-assets.sqlite` — searchable SQLite index over scenes, prefabs,
  MonoBehaviours, materials, shaders, settings, and `ResourceManager`.
- `output/asset-ripper.log` — AssetRipper export diagnostics.
- `output/unity-index.log` — `sfm-tools unity index` diagnostics.

`./tools/sfm-tools.sh unity index` builds `unity-assets.sqlite` (and can be run
directly against an existing `output/` directory without re-running AssetRipper). It resolves
`.meta` GUIDs and `m_Script` references (`.cs` scripts and `Plugins/*.dll`
types), computes full `GameObject` hierarchy paths, indexes resolved
`asset_refs`, `resources`, `shaders` (omitting compiled shader
blobs), and `settings`, and exposes views (`v_gameobjects`, `v_components`,
`v_monobehaviours`, `v_refs`) and FTS5 tables (`fts_assets`, `fts_gameobjects`,
`fts_components`, `fts_shaders`). Bulk geometry/curve assets
and noisy blocks (`Mesh`, `TerrainData`, `ParticleSystem`, `ES3ReferenceMgr` ID
tables, TMP glyph tables) are omitted or summarized while retaining `line_start`
and `line_end` back to `unity-project/`.

Both views share one import through `tools/sfm-asset-ripper.sh` using the pinned
AssetRipper libraries and default settings.

The recipe checks for nonempty asset directories. This does not establish
that every asset exported correctly or that the Unity project builds.
Check the logs for per-asset failures, including font texture export warnings.
