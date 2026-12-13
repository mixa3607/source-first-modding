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
reconstructed_rel="$("$root/tools/sfm-tools.sh" config get datasets.reconstructedRoot)"
reconstructed_root="$([[ "$reconstructed_rel" = /* ]] && printf '%s' "$reconstructed_rel" || printf '%s/%s' "$root" "$reconstructed_rel")"
plans_root="$here/plans"

shopt -s nullglob
assemblies=()
for manifest in "$here"/manifests/*.json; do
    test -s "$manifest"
    assemblies+=("$(basename "$manifest" .json)")
done
if [[ "${#assemblies[@]}" -eq 0 && "$scripting_backend" == "mono" ]]; then
    for csproj in "$reconstructed_root"/*/*.csproj; do
        test -s "$csproj"
        assemblies+=("$(basename "$(dirname "$csproj")")")
    done
fi
if [[ "${#assemblies[@]}" -eq 0 ]]; then
    echo "No manifests found under $here/manifests/." >&2
    exit 1
fi

work="$(mktemp -d "$here/.extract.XXXXXX")"
chmod 0755 "$work"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

for asm in "${assemblies[@]}"; do
    reconstructed_dir="$reconstructed_root/$asm"
    test -s "$reconstructed_dir/$asm.csproj"

    dest="$work/$asm"
    mkdir -p "$dest"
    cp -a "$reconstructed_dir/." "$dest/"
    rm -rf "$dest/bin" "$dest/obj"

    # Keep <asm> directly under $work so relative HintPaths resolve identically to output/<asm>/.
    if [[ -d "$plans_root/$asm" ]] && [[ -n "$(ls -A "$plans_root/$asm")" ]]; then
        "$root/tools/sfm-tools.sh" polish apply-batch \
            --project "$dest/$asm.csproj" \
            --plans "$plans_root/$asm"
    fi

    test -s "$dest/$asm.csproj"
done

mv "$work" "$here/output"
echo "Polished assemblies materialized at $here/output: ${assemblies[*]}"
