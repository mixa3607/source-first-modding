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
    --output "type=local,dest=$work/output/payload" .
test -f "$work/output/payload/BepInEx/core/BepInEx.Unity.IL2CPP.dll"
test -f "$work/output/payload/BepInEx/core/dobby.dll"
test -f "$work/output/payload/winhttp.dll"
test -f "$work/output/payload/dotnet/coreclr.dll"
mv -- "$work/output" output
echo "Built BepInEx $commit in $(pwd)/output/payload"
