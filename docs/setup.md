# Environment Setup and Game Onboarding

## Hard requirements

SFM targets **Windows x64 Unity** games (`IL2CPP` and `Mono`) on a **Windows + WSL2** host:

- **WSL2 (Linux)** runs Bash recipes, Docker Buildx vendor builds, `.NET 10` tools, `Deno`, `Python`, layered profile sync, and isolated `OpenCode` workers.
- **Windows** runs the target game executable, PowerShell process management (`profile` commands), and the standalone Unity Editor workspace on Windows NTFS.

### Host prerequisites

Run `./tools/doctor.sh` from the repository root to verify all host prerequisites, vendor tools, IDA MCP reachability, and the configured Unity Editor in one pass.

- **WSL2 Linux**: Bash, Git, Git LFS, Python 3.11+, .NET 10 SDK, Deno 2.9+, `rg`, `rsync`, `diff`, `curl`, `tar`, `sha256sum`, `flock`, Docker with Buildx.
- **Native RE (`il2cpp` only)**: **IDA Pro 9.5** with its built-in MCP server (`ida-mcp`, exposing `open_database`, `execute_python`, `save_database`, `close_database`) running with access to the repository at the same POSIX path (required for `ida-db`, `cpp2il`, and `reconstruct`; not required when `game.scriptingBackend: mono`).
- **Unity Editor (Windows)**: Unity Hub with the exact Unity Editor version matching the target game (needed at Stage 3 for the standalone Unity project).

## Onboarding a game baseline

1. **Configure [`game.yaml`](../game.yaml)**:
   - Set `game.name`, `game.version`, `game.exeName`, `game.dataDir`, `game.unityVersion`, `game.langVersion`, and `game.scriptingBackend` (`il2cpp` or `mono`, default `il2cpp`).
   - On `mono`, set `datasets.managedDir` (e.g. `original/files/<dataDir>/Managed`) and `datasets.il2cppDatabase: null` so `unity-assets` indexes PE metadata directly. Adjust `mcp.idaPro.url` and other `datasets.*` only if your layout differs from the defaults.
2. **Freeze the original game files** in `original/files/`:
   - Generate `original/manifest.json` with `./original/init-manifest.sh`, define `original/layer.yaml` (see [`original/README.md`](../original/README.md)), and verify with `./original/check.sh`.
   - Never modify `original/files/` or launch the game there.
3. **Create local overrides (`game.local.yaml`)**:
   - Copy [`game.local.example.yaml`](../game.local.example.yaml) to `game.local.yaml` (gitignored).
   - Configure Windows NTFS directories (`/mnt/<drive>/...`): **`profiles.localDir` is required before running any game profile or `extracted/bepinex-libs`** (BepInEx/Doorstop breaks when launched from WSL UNC paths `\\wsl.localhost\...`), and `unityProject.localDir` is required before Stage 3. Keep the main repository itself on the WSL Linux filesystem (`ext4`).
   - Add your LLM provider definitions (`opencode.providers`), API keys (`opencode.env`), and any machine-local endpoint overrides.
   - Layering order and `config get|dump|root` usage are documented in [`tools/Sfm.Tools/docs/config.md`](../tools/Sfm.Tools/docs/config.md).
4. **Install pinned vendor tools**:
   - Run the `fetch.sh` scripts for the tools required by `game.scriptingBackend`:
     - [`vendor/il2cpp-dumper/fetch.sh`](../vendor/il2cpp-dumper/README.md) (`il2cpp` only)
     - [`vendor/cpp2il/fetch.sh`](../vendor/cpp2il/README.md) (`il2cpp` only)
     - [`vendor/ilspy/fetch.sh`](../vendor/ilspy/README.md)
     - [`vendor/asset-ripper/fetch.sh`](../vendor/asset-ripper/README.md)
     - [`vendor/opencode/fetch.sh`](../vendor/opencode/README.md) (required for LLM `class-reconstruct` / `class-polish`)
     - Optional Stage 3 helpers: [`vendor/3dmigoto/fetch.sh`](../vendor/3dmigoto/README.md) (DXBC shader decompilation) and [`vendor/unity-plugins/fetch.sh`](../vendor/unity-plugins/README.md) (pinned non-UPM Unity plugins)
5. **Verify the CLI and configuration**:
   ```bash
   ./tools/sfm-tools.sh config dump --no-local
   ```
   `sfm-tools.sh` silently builds `Sfm.Tools` in Release on first use if the binary is missing.

## Next steps

Follow the stage sequence and lock boundaries in [`docs/workflow.md`](workflow.md), and track per-game progress in [`STATUS.md`](../STATUS.md).
