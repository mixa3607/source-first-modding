#!/usr/bin/env bash
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: ./tools/doctor.sh

Check Windows + WSL2 host prerequisites, repository onboarding state,
pinned vendor tools, IDA Pro MCP reachability, and matching Unity Editor.

Exit codes:
  0  All hard host prerequisites are present (warnings may still be reported).
  1  One or more hard host prerequisites are missing.
EOF
}

case "${1:-}" in
    -h|--help)
        usage
        exit 0
        ;;
    "")
        ;;
    *)
        echo "Unknown argument: $1" >&2
        usage >&2
        exit 2
        ;;
esac

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$tools_dir/.." && pwd)"

fails=0
warns=0

ok() {
    printf '[OK]   %s\n' "$1"
}

warn() {
    warns=$((warns + 1))
    printf '[WARN] %s\n' "$1"
}

fail() {
    fails=$((fails + 1))
    printf '[FAIL] %s\n' "$1"
}

version_ge() {
    python3 - "$1" "$2" <<'PY'
import sys
def parse(v):
    return tuple(int(p) for p in v.split(".")[:3])
sys.exit(0 if parse(sys.argv[1]) >= parse(sys.argv[2]) else 1)
PY
}

echo "=== Host environment (WSL2 + Windows) ==="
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

if command -v python3 >/dev/null 2>&1; then
    py_ver="$(python3 -c 'import sys; print(f"{sys.version_info.major}.{sys.version_info.minor}.{sys.version_info.micro}")')"
    if version_ge "$py_ver" "3.11.0"; then
        ok "python3 ($py_ver)"
    else
        fail "python3 $py_ver is older than required 3.11"
    fi
else
    fail "python3 not found (requires 3.11+)"
fi

if command -v dotnet >/dev/null 2>&1; then
    net10_sdk="$(dotnet --list-sdks 2>/dev/null | awk '/^10\./ {print $1}' | tail -n 1 || true)"
    if [[ -n "$net10_sdk" ]]; then
        ok ".NET 10 SDK ($net10_sdk)"
    else
        fail ".NET 10 SDK not found (installed: $(dotnet --list-sdks 2>/dev/null | awk '{print $1}' | paste -sd, - || echo none))"
    fi
else
    fail "dotnet not found (requires .NET 10 SDK)"
fi

if command -v deno >/dev/null 2>&1; then
    deno_ver="$(deno --version | awk 'NR==1 {print $2}')"
    if command -v python3 >/dev/null 2>&1 && version_ge "$deno_ver" "2.9.0"; then
        ok "deno ($deno_ver)"
    elif ! command -v python3 >/dev/null 2>&1; then
        ok "deno ($deno_ver)"
    else
        fail "deno $deno_ver is older than required 2.9"
    fi
else
    fail "deno not found (requires 2.9+)"
fi

if command -v docker >/dev/null 2>&1; then
    if docker buildx version >/dev/null 2>&1; then
        if docker info >/dev/null 2>&1; then
            ok "docker + buildx (daemon reachable)"
        else
            warn "docker + buildx installed, but daemon is not reachable (needed for vendor/*/fetch.sh)"
        fi
    else
        fail "docker found, but 'docker buildx' plugin is missing"
    fi
else
    fail "docker not found (requires Docker with Buildx)"
fi

missing_utils=()
for util in rg rsync diff curl tar sha256sum flock; do
    if ! command -v "$util" >/dev/null 2>&1; then
        missing_utils+=("$util")
    fi
done
if [[ ${#missing_utils[@]} -eq 0 ]]; then
    ok "CLI utilities (rg, rsync, diff, curl, tar, sha256sum, flock)"
else
    fail "Missing CLI utilities: ${missing_utils[*]}"
fi

echo
echo "=== Repository & native tools ==="
ida_url=""
unity_version=""
unity_exe_cfg=""
scripting_backend="il2cpp"
data_dir=""
if [[ -f "$repo_root/game.yaml" ]]; then
    ok "game.yaml present"
    if command -v dotnet >/dev/null 2>&1 && [[ -n "${net10_sdk:-}" ]]; then
        ida_url="$("$tools_dir/sfm-tools.sh" config get mcp.idaPro.url --repo-root "$repo_root" 2>/dev/null || true)"
        unity_version="$("$tools_dir/sfm-tools.sh" config get game.unityVersion --repo-root "$repo_root" 2>/dev/null || true)"
        scripting_backend="$("$tools_dir/sfm-tools.sh" config get game.scriptingBackend --repo-root "$repo_root" --default il2cpp 2>/dev/null || echo il2cpp)"
        data_dir="$("$tools_dir/sfm-tools.sh" config get game.dataDir --repo-root "$repo_root" 2>/dev/null || true)"
        case "$scripting_backend" in
            il2cpp|mono)
                ok "game.scriptingBackend = $scripting_backend"
                ;;
            *)
                fail "game.scriptingBackend must be 'mono' or 'il2cpp', got: $scripting_backend"
                ;;
        esac
    fi
else
    fail "game.yaml missing at $repo_root/game.yaml"
fi

if [[ -f "$repo_root/game.local.yaml" ]]; then
    ok "game.local.yaml present"
else
    warn "game.local.yaml missing (copy from game.local.example.yaml and configure profiles.localDir, unityProject.localDir, and LLM providers/keys)"
fi

if command -v dotnet >/dev/null 2>&1 && [[ -n "${net10_sdk:-}" && -f "$repo_root/game.yaml" ]]; then
    profiles_local_dir="$("$tools_dir/sfm-tools.sh" config get profiles.localDir --repo-root "$repo_root" 2>/dev/null || true)"
    if [[ -z "$profiles_local_dir" || "$profiles_local_dir" == "null" ]]; then
        fail "profiles.localDir is not configured in game.local.yaml (required on Windows NTFS /mnt/<drive>/...; BepInEx/Doorstop breaks on WSL UNC paths)"
    elif [[ "$profiles_local_dir" =~ ^/mnt/[a-zA-Z]/ ]]; then
        ok "profiles.localDir on Windows NTFS ($profiles_local_dir)"
    else
        fail "profiles.localDir must be on Windows NTFS (/mnt/<drive>/...), got: $profiles_local_dir"
    fi

    unity_local_dir="$("$tools_dir/sfm-tools.sh" config get unityProject.localDir --repo-root "$repo_root" 2>/dev/null || true)"
    if [[ -z "$unity_local_dir" || "$unity_local_dir" == "null" ]]; then
        warn "unityProject.localDir is not configured in game.local.yaml (required on Windows NTFS /mnt/<drive>/... at Stage 3)"
    elif [[ "$unity_local_dir" =~ ^/mnt/[a-zA-Z]/ ]]; then
        ok "unityProject.localDir on Windows NTFS ($unity_local_dir)"
    else
        fail "unityProject.localDir must be on Windows NTFS (/mnt/<drive>/...), got: $unity_local_dir"
    fi

    unity_exe_cfg="$("$tools_dir/sfm-tools.sh" config get unityProject.unityExe --repo-root "$repo_root" 2>/dev/null || true)"
fi

if [[ -d "$repo_root/original/files" && -f "$repo_root/original/manifest.json" ]]; then
    ok "original/files/ and original/manifest.json present"
    if [[ "$scripting_backend" == "mono" && -n "$data_dir" ]]; then
        if [[ -d "$repo_root/original/files/$data_dir/Managed" ]]; then
            ok "Mono Managed assemblies present (original/files/$data_dir/Managed)"
        else
            fail "game.scriptingBackend is 'mono' but original/files/$data_dir/Managed is missing"
        fi
    elif [[ "$scripting_backend" == "il2cpp" && -n "$data_dir" ]]; then
        if [[ -f "$repo_root/original/files/GameAssembly.dll" && -f "$repo_root/original/files/$data_dir/il2cpp_data/Metadata/global-metadata.dat" ]]; then
            ok "IL2CPP baseline files present (GameAssembly.dll, global-metadata.dat)"
        else
            warn "game.scriptingBackend is 'il2cpp' but GameAssembly.dll or global-metadata.dat is missing under original/files/"
        fi
    fi
else
    warn "Game baseline not initialized yet (populate original/files/ and run ./original/init-manifest.sh)"
fi

if [[ "$scripting_backend" == "mono" ]]; then
    ok "IDA Pro MCP skipped (not required for Mono backend)"
elif [[ -n "$ida_url" ]]; then
    http_code="$(curl -sS -o /dev/null -w '%{http_code}' --max-time 2 "$ida_url" 2>/dev/null || true)"
    if [[ -n "$http_code" && "$http_code" != "000" ]]; then
        ok "IDA Pro 9.5 MCP reachable at $ida_url (HTTP $http_code)"
    else
        warn "IDA Pro 9.5 MCP not reachable at $ida_url (required for ida-db, cpp2il hints, and reconstruct)"
    fi
else
    warn "Could not resolve mcp.idaPro.url from config"
fi

if [[ -n "$unity_version" ]]; then
    unity_candidate="${unity_exe_cfg:-}"
    [[ "$unity_candidate" == "null" ]] && unity_candidate=""
    [[ -z "$unity_candidate" ]] && unity_candidate="${UNITY_EXE:-}"
    if [[ "$unity_candidate" == [A-Za-z]:* ]]; then
        unity_candidate="$(wslpath -u "$unity_candidate")"
    fi
    if [[ -n "$unity_candidate" && -f "$unity_candidate" ]]; then
        ok "Unity Editor $unity_version ($unity_candidate)"
    elif [[ -n "$unity_candidate" ]]; then
        fail "Configured Unity Editor executable not found: $unity_candidate"
    else
        warn "unityProject.unityExe is not configured in game.local.yaml (needed at Stage 3; set unityProject.unityExe or UNITY_EXE)"
    fi
fi

echo
echo "=== Pinned vendor tools ==="
if [[ "$scripting_backend" == "mono" ]]; then
    core_vendor_tools=(ilspy asset-ripper opencode)
    for tool in il2cpp-dumper cpp2il; do
        ok "vendor/$tool skipped (not required for Mono backend)"
    done
else
    core_vendor_tools=(il2cpp-dumper cpp2il ilspy asset-ripper opencode)
fi
for tool in "${core_vendor_tools[@]}"; do
    if [[ -d "$repo_root/vendor/$tool/install" ]]; then
        ok "vendor/$tool installed"
    else
        warn "vendor/$tool not installed (run ./vendor/$tool/fetch.sh)"
    fi
done
for tool in 3dmigoto unity-plugins; do
    if [[ -d "$repo_root/vendor/$tool/install" ]]; then
        ok "vendor/$tool installed (optional Stage 3)"
    else
        warn "vendor/$tool not installed (optional Stage 3; run ./vendor/$tool/fetch.sh when needed)"
    fi
done

echo
printf 'Summary: %d failed, %d warnings\n' "$fails" "$warns"
if [[ "$fails" -gt 0 ]]; then
    exit 1
fi
