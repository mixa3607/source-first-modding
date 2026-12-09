#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/c01ns/Il2CppDumper.git"
ref="master"
commit="a5a1d1ef0c53d60d70b0c9acec8179f3f7472c94"

if [[ -e install ]]; then
    echo "install/ already exists; no build needed."
    exit 0
fi

if [[ -f sources/.git && -n "$(git -C sources status --porcelain)" ]]; then
    echo "sources/ has local changes; build stopped." >&2
    exit 1
fi
git submodule update --init --depth 1 -- sources
git -C sources fetch --depth 1 "$repo" "$ref" "$commit"
git -C sources checkout --detach "$commit"

work="$(mktemp -d .fetch.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT
docker buildx build --platform linux/amd64 \
    --build-arg "COMMIT=$commit" \
    --output "type=local,dest=$work/install" .
test -f "$work/install/Il2CppDumper"
mv -- "$work/install" install
echo "Built Il2CppDumper $commit (Linux x64) in $(pwd)/install"
