#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi

decompiled_rel="$("$root/tools/sfm-tools.sh" config get datasets.decompiledRoot)"
decompiled_root="$([[ "$decompiled_rel" = /* ]] && printf '%s' "$decompiled_rel" || printf '%s/%s' "$root" "$decompiled_rel")"
dummy_dir="$root/extracted/il2cpp-metadata/output/DummyDll"
test -s "$dummy_dir/UnityEngine.CoreModule.dll"

shopt -s nullglob
assemblies=()
for manifest in "$here"/manifests/*.json; do
    test -s "$manifest"
    assemblies+=("$(basename "$manifest" .json)")
done
if [[ "${#assemblies[@]}" -eq 0 ]]; then
    echo "No manifests found under $here/manifests/." >&2
    exit 1
fi

work="$(mktemp -d "$here/.extract.XXXXXX")"
chmod 0755 "$work"
trap 'if [[ $? == 0 ]]; then rm -rf -- "$work"; else echo "Failed extraction retained at $work" >&2; fi' EXIT

for asm in "${assemblies[@]}"; do
    baseline_dir="$decompiled_root/$asm"
    overrides_dir="$here/overrides/$asm"
    test -s "$baseline_dir/$asm.csproj"
    test -s "$overrides_dir/SfmReconstructionAttribute.cs"

    dest="$work/data/$asm"
    mkdir -p "$dest"
    cp -a "$baseline_dir/." "$dest/"

    if [[ "$asm" == "Assembly-CSharp" ]]; then
        rm -f "$dest"/--f__AnonymousType*.cs "$dest/-PrivateImplementationDetails-.cs"
    else
        rm -rf "$dest/Cpp2ILInjected" "$dest/Properties"
        rm -f "$dest/UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs"
    fi

    # Retarget <asm>.csproj to Library/net10.0 so the SDK provides modern BCL APIs, and point
    # non-BCL references at Il2CppDumper's DummyDll/ which preserves [DefaultMember] attributes.
    python3 - "$dest/$asm.csproj" "$dummy_dir" "$asm" <<'PY'
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

csproj_path = Path(sys.argv[1])
dummy_dir = Path(sys.argv[2])
asm = sys.argv[3]
tree = ET.parse(csproj_path)
root = tree.getroot()

for elem in root.iter("OutputType"):
    elem.text = "Library"
for elem in root.iter("TargetFramework"):
    elem.text = "net10.0"

for ig in list(root.findall("ItemGroup")):
    if ig.findall("Reference"):
        root.remove(ig)

ref_group = ET.SubElement(root, "ItemGroup")
for dll in sorted(dummy_dir.glob("*.dll")):
    stem = dll.stem
    if stem in {asm, "Assembly-CSharp", "mscorlib", "netstandard", "System"} or stem.startswith(("System.", "Mono.")):
        continue
    ref = ET.SubElement(ref_group, "Reference", Include=stem)
    hint = ET.SubElement(ref, "HintPath")
    hint.text = f"../../../il2cpp-metadata/output/DummyDll/{dll.name}"

ET.indent(tree, space="  ")
tree.write(csproj_path, encoding="utf-8", xml_declaration=False)
csproj_path.write_text(csproj_path.read_text(encoding="utf-8") + "\n", encoding="utf-8")
PY

    cp -a "$overrides_dir/." "$dest/"
    test -s "$dest/$asm.csproj"
    test -s "$dest/SfmReconstructionAttribute.cs"
done

mv "$work/data" "$here/output"
echo "Reconstructed assemblies materialized at $here/output: ${assemblies[*]}"
