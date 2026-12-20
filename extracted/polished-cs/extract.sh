#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi

rename_private_members="$("$root/tools/sfm-tools.sh" config get classPolish.renameObfuscatedPrivateMembers --tool class-polish --default false)"
reconstructed_rel="$("$root/tools/sfm-tools.sh" config get datasets.reconstructedRoot)"
reconstructed_root="$([[ "$reconstructed_rel" = /* ]] && printf '%s' "$reconstructed_rel" || printf '%s/%s' "$root" "$reconstructed_rel")"
plans_root="$here/plans"

shopt -s nullglob
assemblies=()
for csproj in "$reconstructed_root"/*/*.csproj; do
    test -s "$csproj"
    assemblies+=("$(basename "$(dirname "$csproj")")")
done
if [[ "${#assemblies[@]}" -eq 0 ]]; then
    echo "No reconstructed assemblies found under $reconstructed_root. Run ./extracted/reconstructed-cs/extract.sh first." >&2
    exit 1
fi

work="$(mktemp -d "$here/.extract.XXXXXX")"
chmod 0755 "$work"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

for asm in "${assemblies[@]}"; do
    reconstructed_dir="$reconstructed_root/$asm"
    dest="$work/$asm"
    mkdir -p "$dest"
    cp -a "$reconstructed_dir/." "$dest/"
    rm -rf "${dest:?}/bin" "${dest:?}/obj"

    # Keep <asm> directly under $work so relative HintPaths resolve identically to output/<asm>/.
    if [[ -d "$plans_root/$asm" ]] && [[ -n "$(ls -A "$plans_root/$asm")" ]]; then
        apply_args=(
            polish apply-batch
            --project "$dest/$asm.csproj"
            --plans "$plans_root/$asm"
        )
        if [[ "$rename_private_members" == "true" ]]; then
            apply_args+=(--rename-obfuscated-private-members)
        fi
        "$root/tools/sfm-tools.sh" "${apply_args[@]}"
    fi
done

mv "$work" "$here/output"
echo "Polished assemblies materialized at $here/output: ${assemblies[*]}"
