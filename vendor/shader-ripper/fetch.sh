#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/StArraySharp/ShaderRipper.git"
ref="main"
commit="0d27d0c04721c3e266dab44af0c9446ba1ba602c"

shopt -s nullglob
patches=(patches/*.patch)
shopt -u nullglob

patch_hash=""
if ((${#patches[@]} > 0)); then
    patch_hash="$(sha256sum "${patches[@]}" | sha256sum | awk '{print $1}')"
fi
expected_stamp="${commit}:${patch_hash}"

if [[ -f install/.stamp && -f install/src/ShaderRipper/ShaderRipper.csproj ]] &&
   [[ "$(cat install/.stamp)" == "$expected_stamp" ]]; then
    echo "install/ already up to date at $commit; no fetch needed."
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

mkdir -p "$work/src"
cp -a sources/src/ShaderRipper "$work/src/ShaderRipper"
cp -a sources/LICENSE sources/LICENSE-EXCEPTION "$work/"

git -C "$work" init -q
for patch in "${patches[@]}"; do
    git -C "$work" apply --whitespace=nowarn "$(pwd)/$patch"
done
rm -rf "$work/.git"

printf '%s\n' "$expected_stamp" > "$work/.stamp"
chmod 755 "$work"
rm -rf install
mv -T -- "$work" install
echo "Prepared patched ShaderRipper sources ($commit) in $(pwd)/install"
