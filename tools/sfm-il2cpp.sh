#!/usr/bin/env bash
set -euo pipefail

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$tools_dir/.." && pwd)"
dotnet_dir="$tools_dir/dotnet"
common_dir="$dotnet_dir/Sfm.Common"
libcpp2il_dir="$repo_root/vendor/cpp2il/sources/LibCpp2IL"
wasm_dir="$repo_root/vendor/cpp2il/sources/WasmDisassembler"
libcpp2il_proj="$libcpp2il_dir/LibCpp2IL.csproj"
project_dir="$dotnet_dir/Sfm.Il2Cpp"
project="$project_dir/Sfm.Il2Cpp.csproj"
out_dir="$project_dir/bin/linux/Release/net10.0"
dll="$out_dir/Sfm.Il2Cpp.dll"
build_stamp="$out_dir/.build.stamp"

if [[ ! -s "$libcpp2il_proj" ]]; then
    echo "vendor/cpp2il/sources is missing. Run: git submodule update --init --depth 1 vendor/cpp2il/sources" >&2
    exit 1
fi

needs_build() {
    [[ ! -f "$dll" || ! -f "$build_stamp" || "$dll" -nt "$build_stamp" ]] && return 0
    [[ -n "$(find "$project_dir" "$common_dir" "$libcpp2il_dir" "$wasm_dir" "$dotnet_dir/Directory.Build.props" \
        \( -path "$project_dir/bin" -o -path "$project_dir/obj" -o -path "$common_dir/bin" -o -path "$common_dir/obj" -o -path "$libcpp2il_dir/bin" -o -path "$libcpp2il_dir/obj" -o -path "$wasm_dir/bin" -o -path "$wasm_dir/obj" \) -prune -o \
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
