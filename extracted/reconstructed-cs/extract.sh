#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output || -L output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi

decompiled_rel="$("$root/tools/sfm-tools.sh" config get datasets.decompiledRoot)"
decompiled_root="$([[ "$decompiled_rel" = /* ]] && printf '%s' "$decompiled_rel" || printf '%s/%s' "$root" "$decompiled_rel")"

scripting_backend="$("$root/tools/sfm-tools.sh" config get game.scriptingBackend)"
case "$scripting_backend" in
    mono)
        "$root/original/check.sh"
        managed_rel="$("$root/tools/sfm-tools.sh" config get datasets.managedDir 2>/dev/null || true)"
        if [[ -z "$managed_rel" ]]; then
            data_dir="$("$root/tools/sfm-tools.sh" config get game.dataDir)"
            managed_rel="original/files/$data_dir/Managed"
        fi
        ref_dir="$([[ "$managed_rel" = /* ]] && printf '%s' "$managed_rel" || printf '%s/%s' "$root" "$managed_rel")"
        ;;
    il2cpp)
        ref_dir="$root/extracted/il2cpp-metadata/output/DummyDll"
        ;;
    *)
        echo "Unsupported game.scriptingBackend '$scripting_backend' (expected 'il2cpp' or 'mono')." >&2
        exit 1
        ;;
esac
test -s "$ref_dir/UnityEngine.CoreModule.dll"

mapfile -t assemblies < <("$root/tools/sfm-tools.sh" config get reconstruct.userAssemblies --tool reconstruct)
if [[ "${#assemblies[@]}" -eq 0 ]]; then
    echo "reconstruct.userAssemblies in config/reconstruct.yaml must list at least one assembly." >&2
    exit 1
fi

work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

for asm in "${assemblies[@]}"; do
    baseline_dir="$decompiled_root/$asm"
    overrides_dir="$here/overrides/$asm"
    test -s "$baseline_dir/$asm.csproj"

    dest="$work/data/$asm"
    mkdir -p "$dest"
    cp -a "$baseline_dir/." "$dest/"

    "$root/tools/sfm-tools.sh" reconstruct retarget-csproj \
        --project "$dest/$asm.csproj" \
        --ref-dir "$ref_dir" \
        --assembly "$asm" \
        --hint-base-dir "$here/output/$asm" \
        --clean-generated >/dev/null

    if [[ -d "$overrides_dir" ]]; then
        while IFS= read -r -d '' ov_file; do
            rel="${ov_file#"$overrides_dir"/}"
            [[ "$rel" == "SfmReconstructionAttribute.cs" ]] && continue
            if [[ ! -f "$baseline_dir/$rel" ]]; then
                echo "Override '$asm/$rel' has no matching baseline file in '$baseline_dir'. Run 'sfm-tools reconstruct migrate' first." >&2
                exit 1
            fi
        done < <(find "$overrides_dir" -type f -name '*.cs' -print0)

        cp -a "$overrides_dir/." "$dest/"
    fi
done

mv "$work/data" "$here/output"
echo "Reconstructed assemblies materialized at $here/output: ${assemblies[*]}"
