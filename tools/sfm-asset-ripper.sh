#!/usr/bin/env bash
set -euo pipefail

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$tools_dir/.." && pwd)"
common_dir="$tools_dir/Sfm.Common"
vendor_sources="$repo_root/vendor/asset-ripper/sources"
shader_ripper_dll="$repo_root/vendor/shader-ripper/install/ShaderRipper.dll"
project_dir="$tools_dir/Sfm.AssetRipper/Sfm.AssetRipper"
project="$project_dir/Sfm.AssetRipper.csproj"
dll="$project_dir/bin/linux/Release/net11.0/Sfm.AssetRipper.dll"

if [[ ! -f "$vendor_sources/Source/AssetRipper.Export.UnityProjects/AssetRipper.Export.UnityProjects.csproj" ]]; then
    echo "vendor/asset-ripper/sources is not initialized. Run: git submodule update --init -- vendor/asset-ripper/sources" >&2
    exit 1
fi

if [[ ! -s "$shader_ripper_dll" ]]; then
    echo "vendor/shader-ripper/install/ShaderRipper.dll is missing. Run: ./vendor/shader-ripper/fetch.sh" >&2
    exit 1
fi

needs_build() {
    [[ ! -f "$dll" ]] && return 0
    [[ -n "$(find "$project_dir" "$common_dir" "$tools_dir/Directory.Build.props" \
        \( -path "$project_dir/bin" -o -path "$project_dir/obj" -o -path "$common_dir/bin" -o -path "$common_dir/obj" \) -prune -o \
        -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' \) \
        -newer "$dll" -print -quit 2>/dev/null)" ]] && return 0
    if [[ -e "$vendor_sources/.git" && "$vendor_sources/.git" -nt "$dll" ]]; then
        return 0
    fi
    if [[ "$shader_ripper_dll" -nt "$dll" ]]; then
        return 0
    fi
    return 1
}

if needs_build; then
    lock_file="$tools_dir/.dotnet-build.lock"
    (
        flock 9
        if needs_build; then
            if ! build_out="$(dotnet build "$project" -c Release -v quiet --nologo 9>&- 2>&1)"; then
                printf '%s\n' "$build_out" >&2
                exit 1
            fi
        fi
    ) 9>"$lock_file"
fi

exec dotnet "$dll" "$@"
