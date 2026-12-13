#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi

scripting_backend="$("$root/tools/sfm-tools.sh" config get game.scriptingBackend --default il2cpp)"
case "$scripting_backend" in
    il2cpp|mono)
        ;;
    *)
        echo "Unsupported game.scriptingBackend '$scripting_backend' (expected 'il2cpp' or 'mono')." >&2
        exit 1
        ;;
esac

ilspy="$root/vendor/ilspy/install/ilspycmd"
test -x "$ilspy"

work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

log="$work/extract.log"
: > "$log"

decompile_dir() {
    local label="$1"
    local src_dir="$2"
    local out_dir="$3"
    shift 3
    local ref_args=("$@")

    local dll name
    shopt -s nullglob
    for dll in "$src_dir"/*.dll; do
        name="$(basename -- "$dll" .dll)"
        printf '=== [%s] %s ===\n' "$label" "$name" >> "$log"
        mkdir -p "$out_dir/$name"
        "$ilspy" \
            --disable-updatecheck \
            --ignore-decompilation-errors \
            --nested-directories \
            -p \
            "${ref_args[@]}" \
            -o "$out_dir/$name" \
            "$dll" >> "$log" 2>&1
    done
}

if [[ "$scripting_backend" == "mono" ]]; then
    "$root/original/check.sh"
    managed_rel="$("$root/tools/sfm-tools.sh" config get datasets.managedDir 2>/dev/null || true)"
    if [[ -z "$managed_rel" ]]; then
        data_dir="$("$root/tools/sfm-tools.sh" config get game.dataDir)"
        managed_rel="original/files/$data_dir/Managed"
    fi
    managed_dir="$([[ "$managed_rel" = /* ]] && printf '%s' "$managed_rel" || printf '%s/%s' "$root" "$managed_rel")"
    test -s "$managed_dir/UnityEngine.CoreModule.dll"

    # Keep output directories at the same depth as output/ so ilspycmd emits valid relative HintPaths.
    mkdir -p "$work/managed"
    echo "Decompiling Mono managed assemblies from $managed_dir..."
    decompile_dir "managed" "$managed_dir" "$work/managed" -r "$managed_dir"
    test -s "$work/managed/UnityEngine.CoreModule/UnityEngine.CoreModule.csproj"
else
    cpp2il_dir="$root/extracted/cpp2il/output"
    interop_dir="$root/extracted/bepinex-libs/output/interop"
    core_dir="$root/extracted/bepinex-libs/output/core"

    test -s "$cpp2il_dir/UnityEngine.CoreModule.dll"
    test -s "$interop_dir/UnityEngine.CoreModule.dll"

    # Keep output directories at the same depth as output/ so ilspycmd emits valid relative HintPaths.
    mkdir -p "$work/cpp2il" "$work/bepinex-interop"

    echo "Decompiling Cpp2IL assemblies..."
    decompile_dir "cpp2il" "$cpp2il_dir" "$work/cpp2il" -r "$cpp2il_dir"

    # Cpp2IL DLLs omit ModuleKind.Dll and TargetFrameworkAttribute, so ilspycmd defaults to Exe/net40.
    sed -i \
        -e 's|<OutputType>Exe</OutputType>|<OutputType>Library</OutputType>|g' \
        -e 's|<TargetFramework>net40</TargetFramework>|<TargetFramework>net472</TargetFramework>|g' \
        "$work"/cpp2il/*/*.csproj

    echo "Decompiling BepInEx interop assemblies..."
    decompile_dir "bepinex-interop" "$interop_dir" "$work/bepinex-interop" -r "$interop_dir" -r "$core_dir"

    test -s "$work/cpp2il/UnityEngine.CoreModule/UnityEngine.CoreModule.csproj"
    test -s "$work/bepinex-interop/UnityEngine.CoreModule/UnityEngine.CoreModule.csproj"
fi

chmod 755 "$work"
mv -T "$work" "$here/output"
echo "Decompiled C# projects extracted to $here/output"
