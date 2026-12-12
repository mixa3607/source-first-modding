#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi
"$root/original/check.sh"
work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

# AssetRipper loads settings beside its executable. Isolate it from GUI state.
mkdir "$work/tool"
cp -a "$root/vendor/asset-ripper/install/." "$work/tool/"
# Limit the managed heap to 6 GiB by default within the fixed WSL memory budget.
DOTNET_GCHeapHardLimit="${ASSET_RIPPER_GC_HEAP_LIMIT:-0x180000000}" python3 export.py \
    "$work/tool/AssetRipper.GUI.Free" "$root/original/files" "$work/data" "$work"
mv "$work/asset-ripper.log" "$work/data/asset-ripper.log"
mv "$work/server.log" "$work/data/server.log"

il2cpp_db_args=()
if il2cpp_rel="$("$root/tools/sfm-tools.sh" config get datasets.il2cppDatabase 2>/dev/null)" && [[ -n "$il2cpp_rel" ]]; then
    il2cpp_db="$([[ "$il2cpp_rel" = /* ]] && printf '%s' "$il2cpp_rel" || printf '%s/%s' "$root" "$il2cpp_rel")"
    il2cpp_db_args=(--il2cpp-db "$il2cpp_db")
fi
python3 build_index.py "$work/data" "${il2cpp_db_args[@]}"
test -s "$work/data/unity-assets.sqlite"
mv "$work/data" "$here/output"
echo "Unity assets extracted to $here/output"
