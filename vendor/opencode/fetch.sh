#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

version="v2.5.0"
asset="opencode-linux-x64.tar.gz"
url="https://github.com/anomalyco/opencode/releases/download/${version}/${asset}"
sha256="2f98ccdfaeb230b02cefc2088cf550bd35bc4e25118d1e4def4da953acd3e128"

if [[ -e install ]]; then
    echo "install/ already exists; no download needed."
    exit 0
fi

work="$(mktemp -d .fetch.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT

curl -fsSL --retry 3 -o "$work/$asset" "$url"
echo "$sha256  $work/$asset" | sha256sum -c -

mkdir -p "$work/install"
tar -xzf "$work/$asset" -C "$work/install"
test -x "$work/install/opencode"
mv -- "$work/install" install
echo "Installed OpenCode $version (Linux x64) in $(pwd)/install"
