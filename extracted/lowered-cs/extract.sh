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

polished_root="$root/extracted/polished-cs/output"
if [[ "$scripting_backend" == "mono" ]]; then
    "$root/original/check.sh"
    managed_rel="$("$root/tools/sfm-tools.sh" config get datasets.managedDir 2>/dev/null || true)"
    if [[ -z "$managed_rel" ]]; then
        data_dir="$("$root/tools/sfm-tools.sh" config get game.dataDir)"
        managed_rel="original/files/$data_dir/Managed"
    fi
    ref_dll_dir="$([[ "$managed_rel" = /* ]] && printf '%s' "$managed_rel" || printf '%s/%s' "$root" "$managed_rel")"
else
    ref_dll_dir="$root/extracted/il2cpp-metadata/output/DummyDll"
fi

lang_version="$("$root/tools/sfm-tools.sh" config get game.langVersion)"
test -n "$lang_version"

if [[ ! -d "$polished_root" ]]; then
    echo "Polished C# output not found at $polished_root; run extracted/polished-cs/extract.sh first." >&2
    exit 1
fi
if [[ ! -d "$ref_dll_dir" ]]; then
    echo "Reference DLL directory not found at $ref_dll_dir." >&2
    exit 1
fi

shopt -s nullglob
assemblies=()
for csproj in "$polished_root"/*/*.csproj; do
    test -s "$csproj"
    assemblies+=("$(basename "$(dirname "$csproj")")")
done
if [[ "${#assemblies[@]}" -eq 0 ]]; then
    echo "No assembly projects found under $polished_root." >&2
    exit 1
fi

work="$(mktemp -d "$here/.extract.XXXXXX")"
chmod 0755 "$work"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

for asm in "${assemblies[@]}"; do
    src_dir="$polished_root/$asm"
    dest="$work/$asm"
    mkdir -p "$dest"

    "$root/tools/sfm-tools.sh" lower \
        --input "$src_dir" \
        --output "$dest" \
        --lang-version "$lang_version" \
        --assembly-name "$asm" \
        --dummy-dll-dir "$ref_dll_dir"

    sed "s|<LangVersion>[^<]*</LangVersion>|<LangVersion>${lang_version}</LangVersion>|" \
        "$src_dir/$asm.csproj" > "$dest/$asm.csproj"
    test -s "$dest/$asm.csproj"
done

mv "$work" "$here/output"
echo "Lowered C# ${lang_version} assemblies materialized at $here/output: ${assemblies[*]}"
