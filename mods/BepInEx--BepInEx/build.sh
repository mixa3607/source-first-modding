#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
root="$(cd ../.. && pwd)"

if [[ -e output || -L output ]]; then
    echo "output/ already exists; remove it explicitly before rebuilding." >&2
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

if [[ ! -f sources/.git ]]; then
    git submodule update --init -- sources
fi
if [[ -n "$(git -C sources status --porcelain)" ]]; then
    echo "sources/ has local changes; build stopped." >&2
    exit 1
fi
commit="$(git -C sources rev-parse HEAD)"
expected="$(git ls-files --stage -- sources | awk '{print $2}')"
if [[ "$commit" != "$expected" ]]; then
    echo "sources/ differs from the recorded submodule commit; build stopped." >&2
    exit 1
fi

work="$(mktemp -d .build.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT
docker buildx build --platform linux/amd64 \
    --build-arg "COMMIT=$commit" \
    --build-arg "BACKEND=$scripting_backend" \
    --output "type=local,dest=$work/output/payload" .
test -f "$work/output/payload/winhttp.dll"
test -f "$work/output/payload/doorstop_config.ini"
if [[ "$scripting_backend" == "il2cpp" ]]; then
    test -f "$work/output/payload/BepInEx/core/BepInEx.Unity.IL2CPP.dll"
    test -f "$work/output/payload/BepInEx/core/dobby.dll"
    test -f "$work/output/payload/dotnet/coreclr.dll"
else
    test -f "$work/output/payload/BepInEx/core/BepInEx.Unity.Mono.dll"
    test -f "$work/output/payload/BepInEx/core/BepInEx.Unity.Mono.Preloader.dll"
fi
mv -- "$work/output" output
echo "Built BepInEx ($scripting_backend) $commit in $(pwd)/output/payload"
