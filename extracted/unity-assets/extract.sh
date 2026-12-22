#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

cli_guid_baseline=""
while (($# > 0)); do
    case "$1" in
        --guid-baseline)
            (($# >= 2)) || { echo "extract.sh: --guid-baseline requires a path" >&2; exit 2; }
            cli_guid_baseline="$2"
            shift 2
            ;;
        --prev)
            (($# >= 2)) || { echo "extract.sh: --prev requires a version suffix (from extracted/.prev-<ver>)" >&2; exit 2; }
            cli_guid_baseline="$root/extracted/.prev-$2/unity-assets/output/unity-project/ExportedProject"
            shift 2
            ;;
        -h|--help)
            echo "Usage: ./extracted/unity-assets/extract.sh [--guid-baseline <dir> | --prev <ver>]"
            exit 0
            ;;
        *)
            echo "extract.sh: unknown argument: $1" >&2
            exit 2
            ;;
    esac
done

if [[ -e output || -L output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi
"$root/original/check.sh"
work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

mkdir -p "$work/data"
guid_baseline="$cli_guid_baseline"
if [[ -z "$guid_baseline" ]]; then
    guid_baseline="$("$root/tools/sfm-tools.sh" config get datasets.guidBaselineDir --default "")"
fi
if [[ -n "$guid_baseline" && "$guid_baseline" != /* ]]; then
    guid_baseline="$root/$guid_baseline"
fi
if [[ -n "$guid_baseline" && ! -d "$guid_baseline" ]]; then
    echo "GUID baseline directory does not exist: $guid_baseline" >&2
    exit 1
fi

input_dir="$root/original/files"
if [[ -x "$here/hooks/prepare-input.sh" ]]; then
    echo "Running input preparation hook: hooks/prepare-input.sh"
    mkdir -p "$work/input"
    "$here/hooks/prepare-input.sh" "$root/original/files" "$work/input"
    input_dir="$work/input"
fi

ripper_args=(
    export
    --input "$input_dir"
    --primary-content "$work/data/primary-content"
    --unity-project "$work/data/unity-project"
    --log-file "$work/data/asset-ripper.log"
)
if [[ -n "$guid_baseline" ]]; then
    echo "Using GUID baseline from $guid_baseline"
    ripper_args+=(--guid-baseline "$guid_baseline")
fi

# Limit the managed heap to 6 GiB by default within the fixed WSL memory budget.
DOTNET_GCHeapHardLimit="${ASSET_RIPPER_GC_HEAP_LIMIT:-0x180000000}" \
    "$root/tools/sfm-asset-ripper.sh" "${ripper_args[@]}"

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
