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
case "$scripting_backend" in
    il2cpp|mono)
        ;;
    *)
        echo "Unsupported game.scriptingBackend '$scripting_backend' (expected 'il2cpp' or 'mono')." >&2
        exit 1
        ;;
esac

decompiled_rel="$("$root/tools/sfm-tools.sh" config get datasets.decompiledRoot)"
decompiled_root="$([[ "$decompiled_rel" = /* ]] && printf '%s' "$decompiled_rel" || printf '%s/%s' "$root" "$decompiled_rel")"

if [[ "$scripting_backend" == "mono" ]]; then
    "$root/original/check.sh"
    managed_rel="$("$root/tools/sfm-tools.sh" config get datasets.managedDir 2>/dev/null || true)"
    if [[ -z "$managed_rel" ]]; then
        data_dir="$("$root/tools/sfm-tools.sh" config get game.dataDir)"
        managed_rel="original/files/$data_dir/Managed"
    fi
    ref_dir="$([[ "$managed_rel" = /* ]] && printf '%s' "$managed_rel" || printf '%s/%s' "$root" "$managed_rel")"
else
    ref_dir="$root/extracted/il2cpp-metadata/output/DummyDll"
fi
test -s "$ref_dir/UnityEngine.CoreModule.dll"

shopt -s nullglob
assemblies=()
declare -A seen_assemblies=()
for manifest in "$here"/manifests/*.json; do
    test -s "$manifest"
    asm="$(basename "$manifest" .json)"
    if [[ -z "${seen_assemblies[$asm]+x}" ]]; then
        assemblies+=("$asm")
        seen_assemblies["$asm"]=1
    fi
done
if [[ "$scripting_backend" == "mono" ]]; then
    user_asms="$("$root/tools/sfm-tools.sh" config get reconstruct.userAssemblies --tool reconstruct --default "")"
    while IFS= read -r asm; do
        asm="${asm#"${asm%%[![:space:]]*}"}"
        asm="${asm%"${asm##*[![:space:]]}"}"
        if [[ -n "$asm" && -z "${seen_assemblies[$asm]+x}" ]]; then
            assemblies+=("$asm")
            seen_assemblies["$asm"]=1
        fi
    done <<<"$user_asms"
fi
if [[ "${#assemblies[@]}" -eq 0 ]]; then
    if [[ "$scripting_backend" == "mono" ]]; then
        echo "No manifests found under $here/manifests/ and reconstruct.userAssemblies is empty." >&2
    else
        echo "No manifests found under $here/manifests/." >&2
    fi
    exit 1
fi

work="$(mktemp -d "$here/.extract.XXXXXX")"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

for asm in "${assemblies[@]}"; do
    baseline_dir="$decompiled_root/$asm"
    overrides_dir="$here/overrides/$asm"
    test -s "$baseline_dir/$asm.csproj"
    if [[ "$scripting_backend" == "il2cpp" ]]; then
        test -s "$overrides_dir/SfmReconstructionAttribute.cs"
    fi

    dest="$work/data/$asm"
    mkdir -p "$dest"
    cp -a "$baseline_dir/." "$dest/"

    rm -rf "$dest/Cpp2ILInjected" "$dest/Properties"
    rm -f "$dest"/--f__AnonymousType*.cs "$dest/-PrivateImplementationDetails-.cs" \
        "$dest/UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs"

    # Retarget <asm>.csproj to Library/net10.0 so the SDK provides modern BCL APIs, and point
    # non-BCL references at DummyDll/ (IL2CPP) or Managed/ (Mono).
    "$root/tools/sfm-tools.sh" reconstruct retarget-csproj \
        --project "$dest/$asm.csproj" \
        --ref-dir "$ref_dir" \
        --assembly "$asm" \
        --hint-base-dir "$here/output/$asm" >/dev/null

    if [[ -d "$overrides_dir" ]] && [[ -n "$(ls -A "$overrides_dir")" ]]; then
        cp -a "$overrides_dir/." "$dest/"
    fi
    test -s "$dest/$asm.csproj"
    if [[ "$scripting_backend" == "il2cpp" ]]; then
        test -s "$dest/SfmReconstructionAttribute.cs"
    fi
done

mv "$work/data" "$here/output"
echo "Reconstructed assemblies materialized at $here/output: ${assemblies[*]}"
