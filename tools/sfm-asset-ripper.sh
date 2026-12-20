#!/usr/bin/env bash
set -euo pipefail

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$tools_dir/.." && pwd)"
dotnet_dir="$tools_dir/dotnet"
common_dir="$dotnet_dir/Sfm.Common"
d3d_dir="$dotnet_dir/Sfm.D3DDisassembler"
asset_ripper_proj="$repo_root/vendor/asset-ripper/install/Source/AssetRipper.Export.UnityProjects/AssetRipper.Export.UnityProjects.csproj"
asset_ripper_stamp="$repo_root/vendor/asset-ripper/install/.stamp"
shader_ripper_proj="$repo_root/vendor/shader-ripper/install/src/ShaderRipper/ShaderRipper.csproj"
shader_ripper_stamp="$repo_root/vendor/shader-ripper/install/.stamp"
project_dir="$dotnet_dir/Sfm.AssetRipper"
project="$project_dir/Sfm.AssetRipper.csproj"
out_dir="$project_dir/bin/linux/Release/net11.0"
dll="$out_dir/Sfm.AssetRipper.dll"
release_stamp="$out_dir/.release-csproj.stamp"

if [[ ! -s "$asset_ripper_proj" || ! -f "$asset_ripper_stamp" ]]; then
    echo "vendor/asset-ripper/install is missing. Run: ./vendor/asset-ripper/fetch.sh" >&2
    exit 1
fi

expected_ripper_patch_hash="$(cd "$repo_root/vendor/asset-ripper" && sha256sum patches/*.patch | sha256sum | awk '{print $1}')"
if [[ "$(cat "$asset_ripper_stamp")" != *":${expected_ripper_patch_hash}" ]]; then
    echo "vendor/asset-ripper/install is out of date with vendor/asset-ripper/patches/*.patch. Run: ./vendor/asset-ripper/fetch.sh" >&2
    exit 1
fi

if [[ ! -s "$shader_ripper_proj" ]]; then
    echo "vendor/shader-ripper/install/src/ShaderRipper/ShaderRipper.csproj is missing. Run: ./vendor/shader-ripper/fetch.sh" >&2
    exit 1
fi

needs_build() {
    [[ ! -f "$dll" || ! -f "$release_stamp" || "$dll" -nt "$release_stamp" ]] && return 0
    [[ -n "$(find "$project_dir" "$common_dir" "$d3d_dir" "$dotnet_dir/Directory.Build.props" \
        \( -path "$project_dir/bin" -o -path "$project_dir/obj" -o -path "$common_dir/bin" -o -path "$common_dir/obj" -o -path "$d3d_dir/bin" -o -path "$d3d_dir/obj" \) -prune -o \
        \( -type d -o -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' \) \) \
        -newer "$release_stamp" -print -quit 2>/dev/null)" ]] && return 0
    if [[ -f "$asset_ripper_stamp" && "$asset_ripper_stamp" -nt "$release_stamp" ]]; then
        return 0
    fi
    if [[ -f "$shader_ripper_stamp" && "$shader_ripper_stamp" -nt "$release_stamp" ]]; then
        return 0
    fi
    return 1
}

if needs_build; then
    lock_file="$dotnet_dir/.build.lock"
    (
        flock 9
        if needs_build; then
            if ! build_out="$(dotnet build "$project" -c Release -v quiet --nologo 9>&- 2>&1)"; then
                printf '%s\n' "$build_out" >&2
                exit 1
            fi
            touch "$release_stamp"
        fi
    ) 9>"$lock_file"
fi

exec dotnet "$dll" "$@"
