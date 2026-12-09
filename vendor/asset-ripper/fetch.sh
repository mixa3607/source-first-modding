#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/AssetRipper/AssetRipper.git"
ref="master"
commit="a93dccc46f02ad3c2aa86d211879fc744408798b"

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
test -f "$work/install/AssetRipper.GUI.Free"
mv -- "$work/install" install
echo "Built AssetRipper $commit (Linux x64) in $(pwd)/install"
