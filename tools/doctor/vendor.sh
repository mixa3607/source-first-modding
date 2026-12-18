# shellcheck shell=bash
# Pinned vendor tool installation checks.

check_vendor_install() {
    local tool="$1"
    local optional="$2"
    shift 2

    local install_dir="$repo_root/vendor/$tool/install"
    local suffix=""
    if [[ "$optional" == "optional" ]]; then
        suffix=" (optional Stage 3)"
    fi

    if [[ ! -d "$install_dir" ]]; then
        if [[ "$optional" == "optional" ]]; then
            warn "vendor/$tool not installed (optional Stage 3; run ./vendor/$tool/fetch.sh when needed)"
        else
            warn "vendor/$tool not installed (run ./vendor/$tool/fetch.sh)"
        fi
        return
    fi

    local missing=()
    local rel
    for rel in "$@"; do
        if [[ ! -s "$install_dir/$rel" ]]; then
            missing+=("$rel")
        fi
    done

    if [[ ${#missing[@]} -eq 0 ]]; then
        ok "vendor/$tool installed${suffix}"
    else
        warn "vendor/$tool/install is incomplete (missing: ${missing[*]}; remove install/ and rerun ./vendor/$tool/fetch.sh)"
    fi
}

check_vendor() {
    section "Pinned vendor tools"

    if [[ "$scripting_backend" == "mono" ]]; then
        local skipped
        for skipped in il2cpp-dumper cpp2il; do
            ok "vendor/$skipped skipped (not required for Mono backend)"
        done
    else
        check_vendor_install il2cpp-dumper required Il2CppDumper
        check_vendor_install cpp2il required Cpp2IL export_ida_hints.py
    fi

    check_vendor_install ilspy required ilspycmd
    if [[ -f "$repo_root/vendor/asset-ripper/sources/Source/AssetRipper.Export.UnityProjects/AssetRipper.Export.UnityProjects.csproj" ]]; then
        ok "vendor/asset-ripper sources initialized"
    else
        warn "vendor/asset-ripper/sources not initialized (run: git submodule update --init -- vendor/asset-ripper/sources)"
    fi
    check_vendor_install shader-ripper required src/ShaderRipper/ShaderRipper.csproj
    check_vendor_install opencode required opencode

    check_vendor_install 3dmigoto optional cmd_Decompiler.exe
    check_vendor_install unity-plugins optional
}
