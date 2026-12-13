# WSL ↔ Windows Interop Runbook

Operational rules for invoking Windows executables, PowerShell, Unity Editor, and NTFS git/build operations from WSL2 without hangs, CP866 mojibake, CRLF parsing bugs, UNC working-directory failures, or 9P/drvfs slowdowns.

Use the repository wrappers instead of calling `powershell.exe`, `cmd.exe`, or raw `.exe` paths directly from Bash.

## 1. Choose the right wrapper

### PowerShell queries & Windows system tasks → `./tools/win-ps.sh`

See `./tools/win-ps.sh --help` for options. Handles UTF-8 output, safe quoting via `-EncodedCommand`, CRLF stripping, and timeouts.

```bash
# Single command
./tools/win-ps.sh 'Get-Process Unity -ErrorAction SilentlyContinue | Select-Object Id, ProcessName; exit 0'

# Multi-line script via heredoc (zero quoting friction)
./tools/win-ps.sh -t 60 <<'EOF'
Get-ChildItem 'D:\Program Files\Unity\Hub\Editor' | Select-Object -ExpandProperty Name
EOF
```

Gotcha: `Get-Process <name> -ErrorAction SilentlyContinue` still sets `$? = $false` (exit code `1`) when no process matches; append `; exit 0` whenever "not running" is a valid outcome.

### Direct Windows binaries (`Unity.exe`, `git.exe`, game `.exe`) → `./tools/win-exe.sh`

See `./tools/win-exe.sh --help` for options. Avoids PowerShell overhead/quoting, closes stdin, falls back to `/mnt/c` when invoked from WSL ext4, strips `\r`, and enforces a timeout.

```bash
# Windows git on an NTFS Unity repository
./tools/win-exe.sh git.exe -C 'D:\Projects\MyGame-unity-project' status --short

# Heavy git operations (add/commit/lfs) on large Unity repos — override the 30s default timeout
./tools/win-exe.sh -t 300 git.exe -C 'D:\Projects\MyGame-unity-project' commit -m "Initial baseline"

# Direct Unity batchmode invocation (prefer ./Tools/unity.sh inside the Unity repo)
./tools/win-exe.sh -t 600 -C 'D:\Temp' \
  'D:\Program Files\Unity\Hub\Editor\<ver>\Editor\Unity.exe' \
  -batchmode -nographics -quit \
  -projectPath 'D:\Projects\MyGame-unity-project' \
  -logFile 'D:\Temp\unity.log'
```

Gotcha: both `win-ps.sh` and `win-exe.sh` default to a **30-second timeout** (`-t 30`). Always pass `-t 300` (or `-t 0`) for heavy `git.exe` operations (`add`, `commit`, `lfs`, `checkout`) on Unity repositories so the wrapper does not kill `git.exe` mid-operation and leave `.git/index.lock` behind.

## 2. Hard rules

- **Never use `cmd.exe` or `tasklist.exe`.** `cmd.exe` rejects UNC working directories and emits localized OEM codepages (e.g. CP866); `tasklist.exe` emits localized OEM output and can hang over WSL interop/WMI. Use `./tools/win-ps.sh` (`Get-Process`, `Get-CimInstance Win32_Process`, `Stop-Process`) instead.
- **Keep the main repo on WSL ext4, and run Windows binaries on NTFS.** Never launch BepInEx/Doorstop games or Unity Editor projects from WSL ext4 (`\\wsl.localhost\...`). Always place `profiles.localDir` and `unityProject.localDir` under `/mnt/<drive>/...`.
- **Respect 9P/drvfs performance boundaries.** Prefer Linux tools for targeted reads, Python inspection scripts, and small edits. Switch to Windows binaries via `./tools/win-exe.sh` for heavy tree-wide NTFS operations (especially `git.exe` across thousands of Unity assets, bulk unpacking, or Unity builds), where Linux 9P access can be ~100x slower.
- **Convert paths with `wslpath`.** Use `wslpath -w <wsl-path>` when passing WSL paths to Windows tools and `wslpath -u <win-path>` in reverse. Always quote paths containing spaces (`Program Files`).
- **Write Windows tool logs to NTFS, then read from WSL.** Pass `-logFile 'D:\...\something.log'` for Unity or game runs and inspect the resulting file from WSL.
