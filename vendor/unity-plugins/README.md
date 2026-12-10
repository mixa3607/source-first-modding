# External Unity Plugins

Acquires pinned third-party binary Unity plugins that are not available through
Unity Package Manager (UPM) into `install/<plugin>/` with SHA-256 verification.

## Usage

```bash
./vendor/unity-plugins/fetch.sh
```

Plugin sources and pinned checksums live in [`plugins.yaml`](plugins.yaml).
Each plugin is staged atomically and skipped if already present with matching
SHA-256 hashes. Installed binaries are gitignored and consumed during Unity
project bootstrap.
