#!/usr/bin/env bash
set -euo pipefail

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
dotnet_dir="$tools_dir/dotnet"
common_dir="$dotnet_dir/Sfm.Common"
usc_dir="$dotnet_dir/Sfm.UnityShaderCompiler"
verifier_dir="$dotnet_dir/Sfm.ShaderVerifier"
project_dir="$dotnet_dir/Sfm.Tools"
project="$project_dir/Sfm.Tools.csproj"
out_dir="$project_dir/bin/linux/Release/net10.0"
dll="$out_dir/Sfm.Tools.dll"
build_stamp="$out_dir/.build.stamp"

needs_build() {
    [[ ! -f "$dll" || ! -f "$out_dir/shader-verifier/Sfm.ShaderVerifier.dll" || ! -f "$build_stamp" || "$dll" -nt "$build_stamp" ]] && return 0
    [[ -n "$(find "$project_dir" "$common_dir" "$usc_dir" "$verifier_dir" "$dotnet_dir/Directory.Build.props" \
        \( -path "$project_dir/bin" -o -path "$project_dir/obj" -o -path "$common_dir/bin" -o -path "$common_dir/obj" -o -path "$usc_dir/bin" -o -path "$usc_dir/obj" -o -path "$verifier_dir/bin" -o -path "$verifier_dir/obj" \) -prune -o \
        \( -type d -o -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' \) \) \
        -newer "$build_stamp" -print -quit 2>/dev/null)" ]]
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
            touch "$build_stamp"
        fi
    ) 9>"$lock_file"
fi

exec dotnet "$dll" "$@"
