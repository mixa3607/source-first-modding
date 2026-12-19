#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output || -L output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi
"$root/original/check.sh"
work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

mkdir -p "$work/data"
# Limit the managed heap to 6 GiB by default within the fixed WSL memory budget.
DOTNET_GCHeapHardLimit="${ASSET_RIPPER_GC_HEAP_LIMIT:-0x180000000}" \
    "$root/tools/sfm-asset-ripper.sh" export \
    --input "$root/original/files" \
    --primary-content "$work/data/primary-content" \
    --unity-project "$work/data/unity-project" \
    --log-file "$work/data/asset-ripper.log"

for folder in \
    "$work/data/primary-content/Assets" \
    "$work/data/unity-project/ExportedProject/Assets"
do
    if [[ ! -d "$folder" ]] || [[ -z "$(ls -A "$folder")" ]]; then
        echo "Missing or empty export: $folder" >&2
        exit 1
    fi
done

"$root/tools/sfm-tools.sh" unity index --data-dir "$work/data" --repo-root "$root" > "$work/data/unity-index.log" 2>&1
test -s "$work/data/unity-assets.sqlite"
mv "$work/data" "$here/output"
echo "Unity assets extracted to $here/output"
