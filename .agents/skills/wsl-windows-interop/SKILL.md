---
name: wsl-windows-interop
description: >-
  Use whenever invoking Windows executables (Unity.exe, git.exe, game .exe),
  PowerShell, Windows process queries, or heavy file operations under /mnt/<drive>
  from WSL2. Prevents hangs, CP866 mojibake, CRLF bugs, UNC cwd failures, and
  9P/drvfs slowdowns.
---

# WSL ↔ Windows Interop

Read and follow `docs/runbooks/wsl-windows-interop.md`:

- Use `./tools/win-ps.sh` for PowerShell queries and Windows process management (append `; exit 0` after `Get-Process ... -ErrorAction SilentlyContinue` when empty is valid).
- Use `./tools/win-exe.sh` for direct Windows executables (`git.exe` on NTFS Unity repos, `Unity.exe`, game `.exe`).
- Never call `cmd.exe` or `tasklist.exe`.
- Convert paths with `wslpath`, keep Windows logs on NTFS, and use Windows `git.exe` via `./tools/win-exe.sh` for tree-wide git operations on `/mnt/<drive>/...`.
