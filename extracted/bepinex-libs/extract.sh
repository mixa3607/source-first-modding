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

scripting_backend="$("$root/tools/sfm-tools.sh" config get game.scriptingBackend --default il2cpp)"
case "$scripting_backend" in
    il2cpp|mono)
        ;;
    *)
        echo "Unsupported game.scriptingBackend '$scripting_backend' (expected 'il2cpp' or 'mono')." >&2
        exit 1
        ;;
esac

profiles_local_dir="$("$root/tools/sfm-tools.sh" config get profiles.localDir 2>/dev/null || true)"
if [[ ! "$profiles_local_dir" =~ ^/mnt/[a-zA-Z]/ ]]; then
    echo "FAIL: profiles.localDir must be set to a Windows NTFS path (/mnt/<drive>/...) in game.local.yaml (got '${profiles_local_dir:-<unset>}'). BepInEx/Doorstop fails to initialize when launched from WSL UNC paths." >&2
    exit 1
fi

"$root/original/check.sh"

work="$(mktemp -d "$here/.extract.XXXXXX")"
profile="$work/profile"
run_dir=""
cleanup() {
    local status=$?
    if [[ -f "$profile/profile.yaml" ]]; then
        "$root/tools/sfm-tools.sh" profile stop "$profile" >/dev/null 2>&1 || true
    fi
    if [[ $status == 0 ]]; then
        if [[ -n "$run_dir" && "$run_dir" != "$profile/.run" && -d "$run_dir" ]]; then
            rm -rf -- "$run_dir"
            rmdir -- "$(dirname -- "$run_dir")" 2>/dev/null || true
        fi
        rm -rf -- "$work"
    else
        echo "Failed extraction retained at $work" >&2
        if [[ -n "$run_dir" && "$run_dir" != "$profile/.run" && -e "$run_dir" ]]; then
            echo "Failed profile run directory retained at $run_dir" >&2
        fi
    fi
}
trap cleanup EXIT

mkdir -p "$profile"
cat > "$profile/profile.yaml" <<'YAML'
layers:
  - from: /original/layer.yaml
  - from: /mods/BepInEx--BepInEx/layer.yaml
YAML

sync_result="$work/sync.yaml"
"$root/tools/sfm-tools.sh" profile sync "$profile" -o "$sync_result" >/dev/null
run_dir="$(python3 - "$sync_result" <<'PY'
import pathlib, sys
for line in pathlib.Path(sys.argv[1]).read_text(encoding="utf-8").splitlines():
    if line.startswith("runDir:"):
        value = line.split(":", 1)[1].strip()
        if len(value) >= 2 and value[0] == "'" and value[-1] == "'":
            value = value[1:-1].replace("''", "'")
        elif len(value) >= 2 and value[0] == '"' and value[-1] == '"':
            value = value[1:-1].replace('\\"', '"').replace('\\\\', '\\')
        print(value)
        break
PY
)"
if [[ -z "$run_dir" || ! -d "$run_dir" ]]; then
    echo "Failed to resolve profile runDir from $sync_result" >&2
    exit 1
fi

"$root/tools/sfm-tools.sh" profile run "$profile" >/dev/null

log_file="$run_dir/BepInEx/LogOutput.log"
hash_file="$run_dir/BepInEx/interop/assembly-hash.txt"
timeout_seconds=300
deadline=$((SECONDS + timeout_seconds))

while true; do
    if [[ -f "$log_file" ]]; then
        if [[ "$scripting_backend" == "il2cpp" ]]; then
            if grep -qF "Failed to generate Il2Cpp interop assemblies" "$log_file"; then
                echo "BepInEx failed to generate Il2Cpp interop assemblies; see $log_file" >&2
                exit 1
            fi
            if grep -qF "Chainloader startup complete" "$log_file" && [[ -s "$hash_file" ]]; then
                break
            fi
        else
            if grep -qF "Chainloader startup complete" "$log_file"; then
                break
            fi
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
cp -a "$run_dir/BepInEx/core" "$work/data/core"
cp -a "$log_file" "$work/data/LogOutput.log"

if [[ "$scripting_backend" == "il2cpp" ]]; then
    cp -a "$run_dir/BepInEx/interop" "$work/data/interop"
    test -s "$work/data/core/BepInEx.Unity.IL2CPP.dll"
    test -s "$work/data/interop/UnityEngine.CoreModule.dll"
    test -s "$work/data/interop/Il2Cppmscorlib.dll"
else
    test -s "$work/data/core/BepInEx.Unity.Mono.dll"
    test -s "$work/data/core/BepInEx.Unity.Mono.Preloader.dll"
fi

mv "$work/data" "$here/output"
echo "BepInEx ($scripting_backend) libraries extracted to $here/output"
