#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/mixa3607/kuna-il2cpp.git"
ref="main"
commit="34c24be824d7e23b7e943345c1d86de3ca6ef433"

if [[ -e install ]]; then
    if [[ ! -x install/kuna || "$(cat install/.stamp 2>/dev/null || true)" != "$commit" ]]; then
        echo "install/ is outdated or incomplete; move it aside before rebuilding." >&2
        exit 1
    fi
    echo "install/ already matches kuna $commit; no build needed."
    exit 0
fi

if [[ -f sources/.git && -n "$(git -C sources status --porcelain)" ]]; then
    echo "sources/ has local changes; build stopped." >&2
    exit 1
fi
git submodule sync -- sources
git submodule update --init --depth 1 -- sources
if [[ "$(git -C sources rev-parse HEAD)" != "$commit" ]]; then
    git -C sources fetch --depth 1 "$repo" "$ref" "$commit"
    git -C sources checkout --detach "$commit"
fi

work="$(mktemp -d .fetch.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT
docker buildx build --platform linux/amd64 \
    --output "type=local,dest=$work/install" .
test -x "$work/install/kuna"
printf '%s\n' "$commit" > "$work/install/.stamp"
chmod 755 "$work/install"
mv -T -- "$work/install" install
echo "Built kuna $commit (Linux x64) in $(pwd)/install"
