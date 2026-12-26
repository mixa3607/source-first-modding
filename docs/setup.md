# Environment Setup and Game Onboarding

## Hard requirements

SFM targets **Windows Unity** games (`IL2CPP` on `x64`, `Mono` on `x64` or `x86`) on a **Windows + WSL2** host:

- **WSL2 (Linux, `ext4`)** hosts the main repository and runs Bash recipes, Docker Buildx vendor builds, `.NET 10` tools, `Deno`, `Python`, layered profile sync, and isolated `OpenCode` workers.
- **Windows (NTFS `/mnt/<drive>/...`)** hosts `profiles.localDir` (BepInEx/Doorstop fails on WSL UNC paths `\\wsl.localhost\...`), `unityProject.localDir`, native Windows `git.exe`, PowerShell process management, and the matching Unity Editor.

### Host prerequisites

Run `./tools/doctor.sh` from the repository root to verify all host prerequisites, CLI utilities, vendor tools, and the configured Unity Editor in one pass:

- **WSL2 Linux**: `.NET 10 SDK` + `.NET 11 SDK`, `Deno 2.9+`, `Python 3.11+`, Docker with Buildx, Git + Git LFS, and the CLI utilities checked by `./tools/doctor.sh`.
- **Native RE (`il2cpp` only)**: all native IL2CPP tooling (`Sfm.Il2Cpp`, pinned [Kuna](../vendor/kuna/README.md), and pinned [Cpp2IL](../vendor/cpp2il/README.md)) builds locally via `.NET` and Docker Buildx — no proprietary disassembler is required.
- **Windows Stage 3 tools**: Unity Editor matching `game.unityVersion` (`unityProject.unityExe` in `game.local.yaml`), Windows `.NET 10` runtime (`dotnet.exe` on Windows `PATH`, required by `Sfm.ShaderVerifier` during Hard-Lock #2c), and Windows `git.exe` (+ `git-lfs` when LFS is enabled for the Unity repo).

## Onboarding a game baseline

Step-by-step onboarding — acquiring and freezing `original/files/`, configuring [`game.yaml`](../game.yaml) (including Mono overrides `datasets.managedDir` and `datasets.il2cppDatabase: null`), creating gitignored `game.local.yaml` from [`game.local.example.yaml`](../game.local.example.yaml), and installing pinned `vendor/*` tools — lives in **[Stage 0 Runbook](runbooks/stage0-onboarding.md)**.

Configuration layering rules (`config get|dump|root`) live in [`tools/dotnet/Sfm.Tools/docs/config.md`](../tools/dotnet/Sfm.Tools/docs/config.md).

## Next steps

Follow the stage lock contracts in [`docs/workflow.md`](workflow.md), execute stages via [`docs/runbooks/README.md`](runbooks/README.md), and track live progress in [`STATUS.md`](../STATUS.md).
