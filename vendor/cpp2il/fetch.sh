#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/mixa3607/Cpp2IL.git"
ref="development"
commit="e131e53f7492d7f410924f1ee607531178a291ce"

if [[ -e install ]]; then
    if [[ ! -x install/Cpp2IL || "$(cat install/.stamp 2>/dev/null || true)" != "$commit" ]]; then
        echo "install/ is outdated or incomplete; move it aside before rebuilding." >&2
        exit 1
    fi
    echo "install/ already matches Cpp2IL $commit; no build needed."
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
    --build-arg "COMMIT=$commit" \
    --output "type=local,dest=$work/install" .
test -x "$work/install/Cpp2IL"
printf '%s\n' "$commit" > "$work/install/.stamp"
chmod 755 "$work/install"
mv -T -- "$work/install" install
echo "Built Cpp2IL $commit (Linux x64) in $(pwd)/install"
