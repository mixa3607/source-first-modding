#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/StArraySharp/ShaderRipper.git"
ref="main"
commit="0d27d0c04721c3e266dab44af0c9446ba1ba602c"

if [[ -e install ]]; then
    if [[ ! -s install/ShaderRipper.dll ]]; then
        echo "install/ is incomplete; remove it before rebuilding." >&2
        exit 1
    fi
    echo "install/ already exists; no build needed."
    exit 0
fi

if [[ -f sources/.git && -n "$(git -C sources status --porcelain)" ]]; then
    echo "sources/ has local changes; fetch stopped." >&2
    exit 1
fi

git submodule update --init --depth 1 -- sources
if [[ "$(git -C sources rev-parse HEAD)" != "$commit" ]]; then
    git -C sources fetch --depth 1 "$repo" "$ref" "$commit"
    git -C sources checkout --detach "$commit"
fi

work="$(mktemp -d .fetch.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT

cp -a sources/src "$work/src"
git -C "$work" init -q
for patch in patches/*.patch; do
    [[ -f "$patch" ]] || continue
    git -C "$work" apply --whitespace=nowarn "$(pwd)/$patch"
done

dotnet build "$work/src/ShaderRipper/ShaderRipper.csproj" \
    -c Release \
    -p:ShaderNativeRid=linux-x64 \
    -o "$work/install"

test -s "$work/install/ShaderRipper.dll"
cp -a sources/LICENSE sources/LICENSE-EXCEPTION "$work/install/"
mv -T -- "$work/install" install
echo "Built ShaderRipper $commit (Linux x64) in $(pwd)/install"
