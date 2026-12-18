#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

repo="https://github.com/AssetRipper/AssetRipper.git"
ref="master"
commit="a93dccc46f02ad3c2aa86d211879fc744408798b"

shopt -s nullglob
patches=(patches/*.patch)
shopt -u nullglob

patch_hash=""
if ((${#patches[@]} > 0)); then
    patch_hash="$(sha256sum "${patches[@]}" | sha256sum | awk '{print $1}')"
fi
expected_stamp="${commit}:${patch_hash}"

if [[ -f install/.stamp && -f install/Source/AssetRipper.Export.UnityProjects/AssetRipper.Export.UnityProjects.csproj ]] &&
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

git -C sources archive HEAD Source LICENSE.md | tar -x -C "$work"

git -C "$work" init -q
for patch in "${patches[@]}"; do
    git -C "$work" apply --whitespace=nowarn "$(pwd)/$patch"
done
rm -rf "$work/.git"

printf '%s\n' "$expected_stamp" > "$work/.stamp"
chmod 755 "$work"
rm -rf install
mv -T -- "$work" install
echo "Prepared patched AssetRipper sources ($commit) in $(pwd)/install"
