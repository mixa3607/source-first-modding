#!/usr/bin/env bash
set -euo pipefail

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
project="$tools_dir/Sfm.Tools/Sfm.Tools/Sfm.Tools.csproj"
dll="$tools_dir/Sfm.Tools/Sfm.Tools/bin/linux/Release/net10.0/Sfm.Tools.dll"

if [[ ! -f "$dll" ]]; then
    lock_file="$tools_dir/Sfm.Tools/.build.lock"
    (
        flock 9
        if [[ ! -f "$dll" ]]; then
            if ! build_out="$(dotnet build "$project" -c Release -v quiet --nologo 2>&1)"; then
                printf '%s\n' "$build_out" >&2
                exit 1
            fi
        fi
    ) 9>"$lock_file"
fi

exec dotnet "$dll" "$@"
