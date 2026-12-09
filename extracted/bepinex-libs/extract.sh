#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"
root="$(cd ../.. && pwd)"

if [[ -e output || -L output ]]; then
    echo "output/ already exists; move it aside before extracting again." >&2
    exit 1
fi
if [[ ! -d "$root/mods/BepInEx--BepInEx/output/payload" ]]; then
    echo "BepInEx payload is missing; run ./mods/BepInEx--BepInEx/build.sh first." >&2
    exit 1
fi

"$root/original/check.sh"

work="$(mktemp -d "$here/.extract.XXXXXX")"
profile="$work/profile"
cleanup() {
    local status=$?
    if [[ -f "$profile/profile.yaml" ]]; then
        "$root/tools/sfm-tools.sh" profile stop "$profile" >/dev/null 2>&1 || true
    fi
    if [[ $status == 0 ]]; then
        rm -rf -- "$work"
    else
        echo "Failed extraction retained at $work" >&2
    fi
}
trap cleanup EXIT

mkdir -p "$profile"
cat > "$profile/profile.yaml" <<'YAML'
layers:
  - from: /original/layer.yaml
  - from: /mods/BepInEx--BepInEx/layer.yaml
YAML

"$root/tools/sfm-tools.sh" profile sync "$profile" >/dev/null
"$root/tools/sfm-tools.sh" profile run "$profile" >/dev/null

log_file="$profile/.run/BepInEx/LogOutput.log"
hash_file="$profile/.run/BepInEx/interop/assembly-hash.txt"
timeout_seconds=300
deadline=$((SECONDS + timeout_seconds))

while true; do
    if [[ -f "$log_file" ]]; then
        if grep -qF "Failed to generate Il2Cpp interop assemblies" "$log_file"; then
            echo "BepInEx failed to generate Il2Cpp interop assemblies; see $log_file" >&2
            exit 1
        fi
        if grep -qF "Chainloader startup complete" "$log_file" && [[ -s "$hash_file" ]]; then
            break
        fi
    fi

    if ! "$root/tools/sfm-tools.sh" profile status "$profile" 2>/dev/null | grep -q '^status: Running$'; then
        echo "Game exited before BepInEx completed initialization." >&2
        exit 1
    fi

    if (( SECONDS >= deadline )); then
        echo "Timed out after ${timeout_seconds}s waiting for BepInEx initialization." >&2
        exit 1
    fi

    sleep 2
done

"$root/tools/sfm-tools.sh" profile stop "$profile" >/dev/null

mkdir -p "$work/data"
cp -a "$profile/.run/BepInEx/core" "$work/data/core"
cp -a "$profile/.run/BepInEx/interop" "$work/data/interop"
cp -a "$log_file" "$work/data/LogOutput.log"

test -s "$work/data/core/BepInEx.Unity.IL2CPP.dll"
test -s "$work/data/interop/Assembly-CSharp.dll"
test -s "$work/data/interop/Il2Cppmscorlib.dll"

mv "$work/data" "$here/output"
echo "BepInEx libraries extracted to $here/output"
