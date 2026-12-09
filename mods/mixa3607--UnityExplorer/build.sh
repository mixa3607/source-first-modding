#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

if [[ -e output || -L output ]]; then
    echo "output/ already exists; remove it explicitly before rebuilding." >&2
    exit 1
fi

if [[ ! -f sources/.git ]]; then
    git submodule update --init -- sources
fi
if [[ -n "$(git -C sources status --porcelain)" ]]; then
    echo "sources/ or its submodules have local changes; build stopped." >&2
    exit 1
fi
commit="$(git -C sources rev-parse HEAD)"
expected="$(git ls-files --stage -- sources | awk '{print $2}')"
if [[ "$commit" != "$expected" ]]; then
    echo "sources/ differs from the recorded submodule commit; build stopped." >&2
    exit 1
fi
if [[ ! -f sources/UniverseLib/.git ]]; then
    git -C sources submodule update --init --recursive -- UniverseLib
fi

work="$(mktemp -d .build.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT
docker buildx build --platform linux/amd64 \
    --output "type=local,dest=$work/output/payload" .
plugin="$work/output/payload/BepInEx/plugins/sinai-dev-UnityExplorer"
test -f "$plugin/UnityExplorer.BIE.Unity.IL2CPP.CoreCLR.dll"
test -f "$plugin/UniverseLib.BIE.IL2CPP.Interop.dll"
mv -- "$work/output" output
echo "Built UnityExplorer $commit in $(pwd)/output/payload"
