#!/usr/bin/env bash
set -euo pipefail

prev_name=""
force=0

while (($# > 0)); do
    case "$1" in
        --prev-name)
            (($# >= 2)) || { echo "bump-baseline.sh: --prev-name requires a value" >&2; exit 2; }
            prev_name="$2"
            shift 2
            ;;
        --force)
            force=1
            shift
            ;;
        -h|--help)
            echo "Usage: ./tools/bump-baseline.sh [--prev-name <ver>] [--force]"
            echo "Rotate decompiled-cs, unity-assets, and class-*/shader-reconstruct runs into extracted/.prev-<ver>/ and clear Stage 1/2 output/ dirs."
            exit 0
            ;;
        *)
            echo "bump-baseline.sh: unknown argument: $1" >&2
            exit 2
            ;;
    esac
done

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

if [[ -z "$prev_name" ]]; then
    prev_name="$("$root/tools/sfm-tools.sh" config get game.version)"
fi
safe_ver="$(printf '%s' "$prev_name" | tr -cs 'A-Za-z0-9._-' '-')"
safe_ver="${safe_ver#-}"
safe_ver="${safe_ver%-}"
[[ -n "$safe_ver" ]] || { echo "bump-baseline.sh: invalid previous version '$prev_name'" >&2; exit 1; }

prev_root="$root/extracted/.prev-$safe_ver"
pairs=(
    "extracted/decompiled-cs/output:decompiled-cs/output"
    "extracted/unity-assets/output:unity-assets/output"
    "tools/deno/class-reconstruct/runs:runs/class-reconstruct"
    "tools/deno/class-polish/runs:runs/class-polish"
    "tools/deno/shader-reconstruct/runs:runs/shader-reconstruct"
)

to_move=()
for pair in "${pairs[@]}"; do
    [[ -d "$root/${pair%%:*}" ]] && to_move+=("$pair")
done

if ((${#to_move[@]} > 0)); then
    if [[ -e "$prev_root" && "$force" -ne 1 ]]; then
        echo "Target backup '$prev_root' already exists; pass --force or --prev-name <ver>." >&2
        exit 1
    fi
    rm -rf "$prev_root"
    mkdir -p "$prev_root"
    for pair in "${to_move[@]}"; do
        src="$root/${pair%%:*}"
        dst="$prev_root/${pair#*:}"
        mkdir -p "$(dirname "$dst")"
        mv "$src" "$dst"
    done
    echo "Rotated previous outputs to extracted/.prev-$safe_ver/"
fi

rm -rf \
    "$root/extracted/il2cpp-metadata/output" \
    "$root/extracted/ida-db/output" \
    "$root/extracted/cpp2il/output" \
    "$root/extracted/bepinex-libs/output" \
    "$root/extracted/reconstructed-cs/output" \
    "$root/extracted/polished-cs/output"
