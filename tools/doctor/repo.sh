# shellcheck shell=bash
# Repository configuration, game baseline, IDA MCP, and Unity Editor checks.

scripting_backend="il2cpp"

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
}
