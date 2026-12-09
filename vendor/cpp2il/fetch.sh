#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/mixa3607/Cpp2IL.git"
ref="development"
commit="a64cf930d46582b11db7e775272cf4cb02cc9f1e"

if [[ -e install ]]; then
    if [[ ! -x install/Cpp2IL || ! -s install/export_ida_hints.py ]]; then
        echo "install/ is outdated or incomplete; move it aside before rebuilding." >&2
        exit 1
    fi
    echo "install/ already exists; no build needed."
    exit 0
fi

if [[ -f sources/.git && -n "$(git -C sources status --porcelain)" ]]; then
    echo "sources/ has local changes; build stopped." >&2
    exit 1
fi
git submodule sync -- sources
git submodule update --init --depth 1 -- sources
git -C sources fetch --depth 1 "$repo" "$ref" "$commit"
git -C sources checkout --detach "$commit"

work="$(mktemp -d .fetch.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT
docker buildx build --platform linux/amd64 \
    --build-arg "COMMIT=$commit" \
    --output "type=local,dest=$work/install" .
test -x "$work/install/Cpp2IL"
test -s "$work/install/export_ida_hints.py"
mv -T -- "$work/install" install
echo "Built Cpp2IL $commit (Linux x64) in $(pwd)/install"
