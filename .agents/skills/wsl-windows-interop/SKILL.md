---
name: wsl-windows-interop
description: >-
  Use whenever invoking Windows executables (Unity.exe, git.exe, game .exe),
  PowerShell, Windows process queries, or heavy file operations under /mnt/<drive>
  from WSL2. Prevents hangs, CP866 mojibake, CRLF bugs, UNC cwd failures, and
  9P/drvfs slowdowns.
---

# WSL ↔ Windows Interop

Read and follow `docs/runbooks/wsl-windows-interop.md` (use `./tools/win-ps.sh` for PowerShell/process queries, `./tools/win-exe.sh` for direct Windows binaries, never `cmd.exe` or `tasklist.exe`).
