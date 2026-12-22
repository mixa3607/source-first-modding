# shellcheck shell=bash
# Repository configuration, game baseline, IDA MCP, and Unity Editor checks.

scripting_backend="il2cpp"

read_unity_exe_version() {
    local exe_path="$1"
    command -v python3 >/dev/null 2>&1 || return 0
    python3 - "$exe_path" 2>/dev/null <<'PY' || true
import struct, sys

with open(sys.argv[1], "rb") as f:
    dos = f.read(64)
    if len(dos) < 64 or dos[:2] != b"MZ":
        sys.exit(0)
    pe_off = struct.unpack_from("<I", dos, 0x3C)[0]
    f.seek(pe_off)
    pe_hdr = f.read(24)
    if len(pe_hdr) < 24 or pe_hdr[:4] != b"PE\x00\x00":
        sys.exit(0)
    num_sec = struct.unpack_from("<H", pe_hdr, 6)[0]
    opt_size = struct.unpack_from("<H", pe_hdr, 20)[0]
    f.seek(pe_off + 24 + opt_size)
    secs = f.read(num_sec * 40)
    for i in range(num_sec):
        s = i * 40
        if s + 40 > len(secs):
            break
        name = secs[s:s + 8].rstrip(b"\x00")
        raw_size, raw_ptr = struct.unpack_from("<II", secs, s + 16)
        if name == b".rsrc" and raw_size > 0:
            f.seek(raw_ptr)
            data = f.read(raw_size)
            needle = "Unity Version".encode("utf-16-le")
            pos = data.find(needle)
            if pos >= 0:
                tail = data[pos + len(needle):pos + len(needle) + 128]
                # Skip UTF-16-LE NUL padding after key, then read value up to next NUL
                i = 0
                while i + 1 < len(tail) and tail[i:i + 2] == b"\x00\x00":
                    i += 2
                end = i
                while end + 1 < len(tail) and tail[end:end + 2] != b"\x00\x00":
                    end += 2
                if end > i:
                    val = tail[i:end].decode("utf-16-le", errors="ignore").strip()
                    if val:
                        print(val.split("_", 1)[0])
            break
PY
}

check_repo() {
    section "Repository & native tools"

    local ida_url=""
    local unity_version=""
    local unity_exe_cfg=""
    local data_dir=""
    local managed_dir_cfg=""
    local game_assembly_cfg=""
    scripting_backend="il2cpp"

    if [[ -f "$repo_root/game.yaml" ]]; then
        ok "game.yaml present"
        if command -v dotnet >/dev/null 2>&1 && [[ -n "${net10_sdk:-}" ]]; then
            ida_url="$("$tools_dir/sfm-tools.sh" config get mcp.idaPro.url --repo-root "$repo_root" 2>/dev/null || true)"
            unity_version="$("$tools_dir/sfm-tools.sh" config get game.unityVersion --repo-root "$repo_root" 2>/dev/null || true)"
            scripting_backend="$("$tools_dir/sfm-tools.sh" config get game.scriptingBackend --repo-root "$repo_root" 2>/dev/null || true)"
            data_dir="$("$tools_dir/sfm-tools.sh" config get game.dataDir --repo-root "$repo_root" 2>/dev/null || true)"
            managed_dir_cfg="$("$tools_dir/sfm-tools.sh" config get datasets.managedDir --default "" --repo-root "$repo_root" 2>/dev/null || true)"
            game_assembly_cfg="$("$tools_dir/sfm-tools.sh" config get datasets.gameAssembly --default "" --repo-root "$repo_root" 2>/dev/null || true)"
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
        local profiles_local_dir unity_local_dir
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
        if [[ "$scripting_backend" == "mono" ]]; then
            if [[ -z "$managed_dir_cfg" ]]; then
                fail "game.scriptingBackend is 'mono' but datasets.managedDir is not configured in game.yaml"
            else
                local managed_dir
                managed_dir="$([[ "$managed_dir_cfg" = /* ]] && printf '%s' "$managed_dir_cfg" || printf '%s/%s' "$repo_root" "$managed_dir_cfg")"
                if [[ -d "$managed_dir" ]]; then
                    ok "Mono Managed assemblies present ($managed_dir_cfg)"
                else
                    fail "game.scriptingBackend is 'mono' but datasets.managedDir ($managed_dir_cfg) is missing"
                fi
            fi
        elif [[ "$scripting_backend" == "il2cpp" && -n "$data_dir" ]]; then
            if [[ -z "$game_assembly_cfg" ]]; then
                fail "game.scriptingBackend is 'il2cpp' but datasets.gameAssembly is not configured in game.yaml"
            else
                local game_assembly_path
                game_assembly_path="$([[ "$game_assembly_cfg" = /* ]] && printf '%s' "$game_assembly_cfg" || printf '%s/%s' "$repo_root" "$game_assembly_cfg")"
                if [[ -f "$game_assembly_path" && -f "$repo_root/original/files/$data_dir/il2cpp_data/Metadata/global-metadata.dat" ]]; then
                    ok "IL2CPP baseline files present ($game_assembly_cfg, global-metadata.dat)"
                else
                    fail "game.scriptingBackend is 'il2cpp' but $game_assembly_cfg or global-metadata.dat is missing"
                fi
            fi
        fi
    else
        warn "Game baseline not initialized yet (populate original/files/ and run ./original/init-manifest.sh)"
    fi

    if [[ "$scripting_backend" == "mono" ]]; then
        ok "IDA Pro MCP skipped (not required for Mono backend)"
    elif [[ -n "$ida_url" ]]; then
        local http_code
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
        local unity_candidate="${unity_exe_cfg:-}"
        [[ "$unity_candidate" == "null" ]] && unity_candidate=""
        [[ -z "$unity_candidate" ]] && unity_candidate="${UNITY_EXE:-}"
        if [[ "$unity_candidate" == [A-Za-z]:* ]] && command -v wslpath >/dev/null 2>&1; then
            unity_candidate="$(wslpath -u "$unity_candidate" 2>/dev/null || printf '%s' "$unity_candidate")"
        fi
        if [[ -n "$unity_candidate" && -f "$unity_candidate" ]]; then
            local detected_unity_version
            detected_unity_version="$(read_unity_exe_version "$unity_candidate")"
            if [[ -z "$detected_unity_version" ]]; then
                warn "Unity Editor executable exists ($unity_candidate), could not verify version against $unity_version"
            elif [[ "$detected_unity_version" == "$unity_version" ]]; then
                ok "Unity Editor $detected_unity_version ($unity_candidate)"
            else
                fail "Configured Unity Editor version mismatch: $unity_candidate is $detected_unity_version, game.yaml expects $unity_version"
            fi
        elif [[ -n "$unity_candidate" ]]; then
            fail "Configured Unity Editor executable not found: $unity_candidate"
        else
            warn "unityProject.unityExe is not configured in game.local.yaml (needed at Stage 3; set unityProject.unityExe or UNITY_EXE)"
        fi
    fi
}
