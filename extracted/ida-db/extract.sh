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
if [[ "$scripting_backend" != "il2cpp" ]]; then
    echo "ida-db extraction requires game.scriptingBackend=il2cpp (got '$scripting_backend')." >&2
    exit 1
fi

"$root/original/check.sh"

il2cpp_dir="$root/extracted/il2cpp-metadata/output"
for file in script.json il2cpp.h dump.cs; do
    if [[ ! -s "$il2cpp_dir/$file" ]]; then
        echo "Missing $il2cpp_dir/$file; run ./extracted/il2cpp-metadata/extract.sh first." >&2
        exit 1
    fi
done

game_assembly_rel="$("$root/tools/sfm-tools.sh" config get datasets.gameAssembly)"
game_assembly="$([[ "$game_assembly_rel" = /* ]] && printf '%s' "$game_assembly_rel" || printf '%s/%s' "$root" "$game_assembly_rel")"

work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

cp "$game_assembly" "$work/GameAssembly.dll"
mkdir -p "$work/data"

deno run --config "$root/tools/deno/deno.json" \
    --allow-read --allow-net --allow-env --allow-run \
    "$root/tools/deno/ida-db/cli.ts" \
    --set "idaDb.binary=$work/GameAssembly.dll" \
    --set "idaDb.scriptJson=$il2cpp_dir/script.json" \
    --set "idaDb.il2cppH=$il2cpp_dir/il2cpp.h" \
    --set "idaDb.dumpCs=$il2cpp_dir/dump.cs" \
    --set "idaDb.helperScript=$here/apply_il2cpp.py" > "$work/extract.log" 2>&1

test -s "$work/GameAssembly.dll.i64"
mv "$work/GameAssembly.dll.i64" "$work/data/GameAssembly.dll.i64"
cp "$work/data/GameAssembly.dll.i64" "$work/data/GameAssembly.dll.i64.bak"
rm -f "$work/GameAssembly.dll"
mv "$work/extract.log" "$work/data/extract.log"
mv "$work/data" "$here/output"
echo "IDA Pro 9.5 database extracted to $here/output/GameAssembly.dll.i64"
