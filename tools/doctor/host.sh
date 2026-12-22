# shellcheck shell=bash
# Host environment (WSL2 + Windows interop + Git) checks.

check_host() {
    section "Host environment (WSL2 + Windows)"

    if [[ "$repo_root" =~ ^/mnt/[a-zA-Z](/|$) ]]; then
        fail "Repository is located on Windows NTFS ($repo_root); clone on WSL Linux filesystem (ext4) to avoid 9P/drvfs slowdowns and permission/hardlink issues"
    else
        ok "Repository on WSL Linux filesystem ($repo_root)"
    fi

    if command -v wslpath >/dev/null 2>&1 && command -v powershell.exe >/dev/null 2>&1; then
        ok "WSL2 Windows interop (wslpath, powershell.exe)"
    else
        fail "WSL2 Windows interop missing (requires wslpath and powershell.exe on PATH)"
    fi

    if command -v git >/dev/null 2>&1; then
        ok "git ($(git --version | awk '{print $3}'))"
        if git lfs version >/dev/null 2>&1; then
            ok "git-lfs ($(git lfs version | awk '{print $1}'))"
        else
            fail "git-lfs not installed (required for original/files and Unity Git LFS repo)"
        fi
    else
        fail "git not found"
    fi

    if command -v git.exe >/dev/null 2>&1; then
        local win_git_ver win_lfs_ver
        win_git_ver="$("$tools_dir/win-exe.sh" git.exe --version 2>/dev/null | awk '{print $3}' || true)"
        if [[ -n "$win_git_ver" ]]; then
            ok "Windows git.exe ($win_git_ver)"
            win_lfs_ver="$("$tools_dir/win-exe.sh" git.exe lfs version 2>/dev/null | awk '{print $1}' || true)"
            if [[ -n "$win_lfs_ver" ]]; then
                ok "Windows git-lfs ($win_lfs_ver)"
            else
                warn "Windows git-lfs not installed (needed at Hard-Lock #2 / Stage 3a if the NTFS Unity repo uses Git LFS)"
            fi
        else
            warn "Windows git.exe found on PATH, but failed to execute (needed at Hard-Lock #2 / Stage 3a for fast NTFS Unity repo operations)"
        fi
    else
        warn "Windows git.exe not found on PATH (needed at Hard-Lock #2 / Stage 3a for fast NTFS Unity repo operations)"
    fi

    if command -v dotnet.exe >/dev/null 2>&1; then
        local win_net10_rt
        win_net10_rt="$("$tools_dir/win-exe.sh" dotnet.exe --list-runtimes 2>/dev/null | tr -d '\r' | awk '/^Microsoft\.NETCore\.App 10\./ {print $2}' | tail -n 1 || true)"
        if [[ -n "$win_net10_rt" ]]; then
            ok "Windows .NET 10 runtime ($win_net10_rt)"
        else
            warn "Windows dotnet.exe found on PATH, but Microsoft.NETCore.App 10.x runtime is missing (required by Sfm.ShaderVerifier / Hard-Lock #2c)"
        fi
    else
        warn "Windows dotnet.exe not found on PATH (required by Sfm.ShaderVerifier / Hard-Lock #2c)"
    fi
}
