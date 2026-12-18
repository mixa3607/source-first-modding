#!/usr/bin/env bash
set -euo pipefail

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
dotnet_dir="$tools_dir/dotnet"
common_dir="$dotnet_dir/Sfm.Common"
project_dir="$dotnet_dir/Sfm.Tools"
project="$project_dir/Sfm.Tools.csproj"
dll="$project_dir/bin/linux/Release/net10.0/Sfm.Tools.dll"

needs_build() {
    [[ ! -f "$dll" ]] && return 0
    [[ -n "$(find "$project_dir" "$common_dir" "$dotnet_dir/Directory.Build.props" \
        \( -path "$project_dir/bin" -o -path "$project_dir/obj" -o -path "$common_dir/bin" -o -path "$common_dir/obj" \) -prune -o \
        -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' \) \
        -newer "$dll" -print -quit 2>/dev/null)" ]]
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
        fi
    ) 9>"$lock_file"
fi

exec dotnet "$dll" "$@"
