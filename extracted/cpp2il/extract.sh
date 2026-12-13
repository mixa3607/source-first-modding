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
    echo "cpp2il extraction requires game.scriptingBackend=il2cpp (got '$scripting_backend')." >&2
    exit 1
fi

install="$root/vendor/cpp2il/install"
exe_name="$("$root/tools/sfm-tools.sh" config get game.exeName)"
idb_rel="$("$root/tools/sfm-tools.sh" config get datasets.idaDatabase)"
idb="$([[ "$idb_rel" = /* ]] && printf '%s' "$idb_rel" || printf '%s/%s' "$root" "$idb_rel")"
ida_mcp_url="${IDA_MCP_URL:-$("$root/tools/sfm-tools.sh" config get mcp.idaPro.url)}"
if [[ ! -x "$install/Cpp2IL" || ! -s "$install/export_ida_hints.py" ]]; then
    echo "Cpp2IL with the IDA hints exporter is required; see vendor/cpp2il/README.md." >&2
    exit 1
fi
if [[ ! -s "$idb" ]]; then
    echo "Missing $idb; run ./extracted/ida-db/extract.sh first." >&2
    exit 1
fi

"$root/original/check.sh"
work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT
echo "Exporting IDA hints..."
IDA_MCP_URL="$ida_mcp_url" python3 "$install/export_ida_hints.py" --idb "$idb" --out "$work/ida-hints.json" > "$work/extract.log" 2>&1
test -s "$work/ida-hints.json"
echo "Recovering IL assemblies..."
(
    cd "$work"
    "$install/Cpp2IL" \
        --game-path "$root/original/files" \
        --exe-name "$exe_name" \
        --use-processor attributeanalyzer \
        --output-as dll_il_recovery \
        --ida-hints "$work/ida-hints.json" \
        --output-to "$work/data" >> extract.log 2>&1
)
test -s "$work/data/UnityEngine.CoreModule.dll"
mv "$work/extract.log" "$work/data/extract.log"
mv -T "$work/data" "$here/output"
echo "Recovered assemblies extracted to $here/output"
