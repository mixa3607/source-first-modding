#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/AssetRipper/AssetRipper.git"
ref="master"
commit="a93dccc46f02ad3c2aa86d211879fc744408798b"

if [[ -f sources/.git && -n "$(git -C sources status --porcelain)" ]]; then
    echo "sources/ has local changes; fetch stopped." >&2
    exit 1
fi

git submodule update --init --depth 1 -- sources
if [[ "$(git -C sources rev-parse HEAD)" != "$commit" ]]; then
    git -C sources fetch --depth 1 "$repo" "$ref" "$commit"
    git -C sources checkout --detach "$commit"
fi
echo "AssetRipper sources ready at $commit"
