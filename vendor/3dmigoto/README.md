# 3Dmigoto (`cmd_Decompiler`)

Pinned D3D11 DXBC-to-HLSL decompiler from [bo3b/3Dmigoto](https://github.com/bo3b/3Dmigoto) releases. Only the standalone `cmd_Decompiler/` directory is kept in `install/`.

## Usage

```bash
./vendor/3dmigoto/fetch.sh
```

Entry point: `vendor/3dmigoto/install/cmd_Decompiler.exe` (Windows PE executable; invoked via `./tools/sfm-tools.sh unity extract-shaders` or `./tools/win-exe.sh` from WSL).

Requires `7z`, `curl`, and `sha256sum` on `PATH`. Version and archive SHA-256 are pinned in [`fetch.sh`](fetch.sh). Existing `install/` directories are skipped; remove `install/` before re-fetching.
