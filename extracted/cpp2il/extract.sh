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
    echo "cpp2il extraction requires game.scriptingBackend=il2cpp (got '$scripting_backend')." >&2
    exit 1
fi

install="$root/vendor/cpp2il/install"
exe_name="$("$root/tools/sfm-tools.sh" config get game.exeName)"
game_assembly_rel="$("$root/tools/sfm-tools.sh" config get datasets.gameAssembly)"
game_assembly="$([[ "$game_assembly_rel" = /* ]] && printf '%s' "$game_assembly_rel" || printf '%s/%s' "$root" "$game_assembly_rel")"
kuna_bin_rel="$("$root/tools/sfm-tools.sh" config get kuna.binary)"
kuna_bin="$([[ "$kuna_bin_rel" = /* ]] && printf '%s' "$kuna_bin_rel" || printf '%s/%s' "$root" "$kuna_bin_rel")"
il2cpp_db_rel="$("$root/tools/sfm-tools.sh" config get datasets.il2cppDatabase)"
il2cpp_db="$([[ "$il2cpp_db_rel" = /* ]] && printf '%s' "$il2cpp_db_rel" || printf '%s/%s' "$root" "$il2cpp_db_rel")"
kuna_meta="$(dirname -- "$il2cpp_db")"
if [[ ! -x "$install/Cpp2IL" ]]; then
    echo "Cpp2IL is required; see vendor/cpp2il/README.md." >&2
    exit 1
fi
if [[ ! -x "$kuna_bin" ]]; then
    echo "Kuna is required ($kuna_bin); see vendor/kuna/README.md." >&2
    exit 1
fi
if [[ ! -f "$game_assembly" ]]; then
    echo "Missing GameAssembly at $game_assembly (datasets.gameAssembly=$game_assembly_rel)" >&2
    exit 1
fi
if [[ ! -s "$kuna_meta/kuna-metadata.json" ]]; then
    echo "Missing Kuna IL2CPP metadata bundle at $kuna_meta/kuna-metadata.json; run ./extracted/il2cpp-metadata/extract.sh first." >&2
    exit 1
fi

"$root/original/check.sh"
work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

echo "Exporting Kuna native hints..."
"$kuna_bin" il2cpp hints "$game_assembly" \
    --il2cpp-dir "$kuna_meta" \
    -o "$work/native-hints.json" > "$work/extract.log" 2>&1
test -s "$work/native-hints.json"
echo "Recovering IL assemblies..."
(
    cd "$work"
    "$install/Cpp2IL" \
        --game-path "$root/original/files" \
        --exe-name "$exe_name" \
        --use-processor attributeanalyzer \
        --output-as dll_il_recovery \
        --native-hints "$work/native-hints.json" \
        --output-to "$work/data" >> extract.log 2>&1
)
test -s "$work/data/UnityEngine.CoreModule.dll"
mv "$work/extract.log" "$work/data/extract.log"
mv -T "$work/data" "$here/output"
echo "Recovered assemblies extracted to $here/output"
