#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output || -L output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi
scripting_backend="$("$root/tools/sfm-tools.sh" config get game.scriptingBackend)"
if [[ "$scripting_backend" != "il2cpp" ]]; then
    echo "il2cpp-metadata extraction requires game.scriptingBackend=il2cpp (got '$scripting_backend')." >&2
    exit 1
fi
"$root/original/check.sh"

game_assembly_rel="$("$root/tools/sfm-tools.sh" config get datasets.gameAssembly)"
game_assembly="$([[ "$game_assembly_rel" = /* ]] && printf '%s' "$game_assembly_rel" || printf '%s/%s' "$root" "$game_assembly_rel")"
data_dir="$("$root/tools/sfm-tools.sh" config get game.dataDir)"
unity_version="$("$root/tools/sfm-tools.sh" config get game.unityVersion)"
metadata_path="$root/original/files/$data_dir/il2cpp_data/Metadata/global-metadata.dat"

work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

mkdir "$work/data"
"$root/tools/sfm-il2cpp.sh" export \
    --game-assembly "$game_assembly" \
    --metadata "$metadata_path" \
    --unity-version "$unity_version" \
    --output-dir "$work/data" > "$work/extract.log" 2>&1

for file in kuna-metadata.json types.h il2cpp.sqlite; do
    test -s "$work/data/$file"
done
mv "$work/extract.log" "$work/data/extract.log"
mv -T "$work/data" "$here/output"
echo "Metadata extracted to $here/output"
