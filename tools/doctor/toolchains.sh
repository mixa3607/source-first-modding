# shellcheck shell=bash
# Core language runtimes and container toolchain checks.

net10_sdk=""

check_toolchains() {
    section "Runtimes & containers"

    if command -v python3 >/dev/null 2>&1; then
        local py_ver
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

        local net11_sdk
        net11_sdk="$(dotnet --list-sdks 2>/dev/null | awk '/^11\./ {print $1}' | tail -n 1 || true)"
        if [[ -n "$net11_sdk" ]]; then
            ok ".NET 11 SDK ($net11_sdk)"
        else
            fail ".NET 11 SDK not found (required by tools/dotnet/Sfm.AssetRipper)"
        fi
    else
        fail "dotnet not found (requires .NET 10 and .NET 11 SDKs)"
    fi

    if command -v deno >/dev/null 2>&1; then
        local deno_ver
        deno_ver="$(deno --version | awk 'NR==1 {print $2}')"
        if version_ge "$deno_ver" "2.9.0"; then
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
}
