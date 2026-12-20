# External Unity Plugins

Acquires pinned third-party Unity plugins that are not available through Unity
Package Manager (UPM) into `install/<plugin>/` — raw binary files (`files`),
`.zip` / NuGet `.nupkg` bundles (`archives`, SHA-256 verified), and non-UPM Git
script repositories (`git`, pinned to a 40-character commit SHA).

## Usage

```bash
./vendor/unity-plugins/fetch.sh
```

Delegates to `./tools/sfm-tools.sh unity fetch-plugins` (see [`tools/dotnet/Sfm.Tools/docs/unity.md`](../../tools/dotnet/Sfm.Tools/docs/unity.md#unity-fetch-plugins)).
Plugin sources and pinned checksums/commits live under `unityPlugins` in [`config/unity-plugins.yaml`](../../config/unity-plugins.yaml).
Each plugin is staged atomically, checked against path traversal and symlinks,
and skipped if already present with matching verification hashes. Installed
files are gitignored and consumed during Unity project bootstrap.
