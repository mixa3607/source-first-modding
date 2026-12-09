# OpenCode

Prebuilt Linux x64 [OpenCode](https://github.com/anomalyco/opencode) CLI binary pinned by release tag and SHA-256 in
[`fetch.sh`](fetch.sh).

Requires Bash, `curl`, `sha256sum`, `tar`, and network access to GitHub Releases.

```bash
./vendor/opencode/fetch.sh
```

`fetch.sh` installs the standalone `opencode` binary into `install/opencode`. Move an existing `install/` aside before
fetching a different release.

## Update

Set `version` and `sha256` in [`fetch.sh`](fetch.sh) to the target GitHub release tag and `opencode-linux-x64.tar.gz`
checksum from `SHA256SUMS`.
