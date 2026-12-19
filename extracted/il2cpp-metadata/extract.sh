#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output || -L output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi
scripting_backend="$("$root/tools/sfm-tools.sh" config get game.scriptingBackend --default il2cpp)"
if [[ "$scripting_backend" != "il2cpp" ]]; then
    echo "il2cpp-metadata extraction requires game.scriptingBackend=il2cpp (got '$scripting_backend')." >&2
    exit 1
fi
"$root/original/check.sh"

game_assembly_rel="$("$root/tools/sfm-tools.sh" config get datasets.gameAssembly)"
game_assembly="$([[ "$game_assembly_rel" = /* ]] && printf '%s' "$game_assembly_rel" || printf '%s/%s' "$root" "$game_assembly_rel")"
data_dir="$("$root/tools/sfm-tools.sh" config get game.dataDir)"

work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

# Il2CppDumper reads config.json beside its resolved executable path (/proc/self/exe);
# copy only the apphost binary + config.json and symlink the self-contained runtime files.
mkdir "$work/tool"
for entry in "$root/vendor/il2cpp-dumper/install"/*; do
    name="$(basename "$entry")"
    if [[ "$name" == "Il2CppDumper" || "$name" == "Il2CppDumper.exe" ]]; then
        cp -p "$entry" "$work/tool/$name"
    elif [[ "$name" != "config.json" ]]; then
        ln -s "$entry" "$work/tool/$name"
    fi
done
cp config.json "$work/tool/config.json"
mkdir "$work/data"
(
    cd "$work"
    ./tool/Il2CppDumper \
        "$game_assembly" \
        "$root/original/files/$data_dir/il2cpp_data/Metadata/global-metadata.dat" \
        "$work/data" > extract.log 2>&1
)
for file in script.json stringliteral.json il2cpp.h DummyDll/UnityEngine.CoreModule.dll; do
    test -s "$work/data/$file"
done
"$root/tools/sfm-tools.sh" reconstruct il2cpp-index \
    --input-dir "$work/data" \
    --output "$work/data/il2cpp.sqlite" >> "$work/extract.log" 2>&1
test -s "$work/data/il2cpp.sqlite"
mv "$work/extract.log" "$work/data/extract.log"
mv "$work/data" "$here/output"
echo "Metadata extracted to $here/output"
