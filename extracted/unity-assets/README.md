# Unity assets

Run from the repository root:

```bash
./extracted/unity-assets/extract.sh
```

Requires Bash, Python 3.11+, and the installed Linux x64
[`vendor/asset-ripper/`](../../vendor/asset-ripper/README.md) tool.
Allow roughly 15 GB for both exports and additional space for temporary files.
The managed heap is capped at 6 GiB; native allocations need additional RAM.

Input: the verified `original/files/` baseline.

Outputs:

- `output/primary-content/` — direct asset exports, assemblies, and scripts.
- `output/unity-project/` — reconstructed Unity project and auxiliary files.
- `output/unity-assets.sqlite` — searchable SQLite index over scenes, prefabs,
  MonoBehaviours, materials, shaders, settings, and `ResourceManager`.
- `output/asset-ripper.log` and `output/server.log` — tool diagnostics.

`build_index.py` builds `unity-assets.sqlite` (and can be run directly against
an existing `output/` directory without re-running AssetRipper). It resolves
`.meta` GUIDs and `m_Script` references (`.cs` scripts and `Plugins/*.dll`
types), computes full `GameObject` hierarchy paths, indexes resolved
`asset_refs`, `resources`, `shaders` (omitting compiled shader
blobs), and `settings`, and exposes views (`v_gameobjects`, `v_components`,
`v_monobehaviours`, `v_refs`) and FTS5 tables (`fts_assets`, `fts_gameobjects`,
`fts_components`, `fts_shaders`). Bulk geometry/curve assets
and noisy blocks (`Mesh`, `TerrainData`, `ParticleSystem`, `ES3ReferenceMgr` ID
tables, TMP glyph tables) are omitted or summarized while retaining `line_start`
and `line_end` back to `unity-project/`.

Both views share one import. `export.py` starts a private headless AssetRipper
server on an OS-assigned loopback port and stops it after export.
The recipe uses a private tool copy and the pinned build's default settings.

The recipe checks for nonempty asset directories. This does not establish
that every asset exported correctly or that the Unity project builds.
Check the logs for per-asset failures, including font texture export warnings.
