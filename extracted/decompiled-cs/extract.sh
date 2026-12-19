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

lang_version="$("$root/tools/sfm-tools.sh" config get game.langVersion --default 9.0)"

work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

log="$work/extract.log"
: > "$log"

if [[ "$scripting_backend" == "mono" ]]; then
    "$root/original/check.sh"
    managed_rel="$("$root/tools/sfm-tools.sh" config get datasets.managedDir 2>/dev/null || true)"
    if [[ -z "$managed_rel" ]]; then
        data_dir="$("$root/tools/sfm-tools.sh" config get game.dataDir)"
        managed_rel="original/files/$data_dir/Managed"
    fi
    managed_dir="$([[ "$managed_rel" = /* ]] && printf '%s' "$managed_rel" || printf '%s/%s' "$root" "$managed_rel")"
    test -s "$managed_dir/UnityEngine.CoreModule.dll"

    echo "Decompiling Mono managed assemblies from $managed_dir (C# $lang_version)..."
    "$root/tools/sfm-tools.sh" reconstruct decompile \
        --input-dir "$managed_dir" \
        --output-dir "$work/managed" \
        --reference-dir "$managed_dir" \
        --lang-version "$lang_version" \
        --hint-base-dir "$here/output/managed" >> "$log" 2>&1
    test -s "$work/managed/UnityEngine.CoreModule/UnityEngine.CoreModule.csproj"
else
    cpp2il_dir="$root/extracted/cpp2il/output"
    interop_dir="$root/extracted/bepinex-libs/output/interop"
    core_dir="$root/extracted/bepinex-libs/output/core"

    test -s "$cpp2il_dir/UnityEngine.CoreModule.dll"
    test -s "$interop_dir/UnityEngine.CoreModule.dll"

    echo "Decompiling Cpp2IL assemblies (C# $lang_version)..."
    "$root/tools/sfm-tools.sh" reconstruct decompile \
        --input-dir "$cpp2il_dir" \
        --output-dir "$work/cpp2il" \
        --reference-dir "$cpp2il_dir" \
        --lang-version "$lang_version" \
        --force-library \
        --target-framework net472 \
        --hint-base-dir "$here/output/cpp2il" >> "$log" 2>&1

    echo "Decompiling BepInEx interop assemblies (C# $lang_version)..."
    "$root/tools/sfm-tools.sh" reconstruct decompile \
        --input-dir "$interop_dir" \
        --output-dir "$work/bepinex-interop" \
        --reference-dir "$interop_dir" \
        --reference-dir "$core_dir" \
        --lang-version "$lang_version" \
        --hint-base-dir "$here/output/bepinex-interop" >> "$log" 2>&1

    test -s "$work/cpp2il/UnityEngine.CoreModule/UnityEngine.CoreModule.csproj"
    test -s "$work/bepinex-interop/UnityEngine.CoreModule/UnityEngine.CoreModule.csproj"
fi

chmod 755 "$work"
mv -T "$work" "$here/output"
echo "Decompiled C# projects extracted to $here/output"
