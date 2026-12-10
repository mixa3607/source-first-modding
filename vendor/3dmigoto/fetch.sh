#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

version="1.4.10"
asset="3Dmigoto_v${version}.7z"
url="https://github.com/bo3b/3Dmigoto/releases/download/${version}/${asset}"
sha256="b778440629db09f17fc37edf913fde1288053c8605390bcbae742b30505ff026"

if [[ -e install ]]; then
    echo "install/ already exists; no download needed."
    exit 0
fi

work="$(mktemp -d .fetch.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT

curl -fsSL --retry 3 -o "$work/$asset" "$url"
echo "$sha256  $work/$asset" | sha256sum -c -

mkdir -p "$work/extracted" "$work/install"
if command -v 7z >/dev/null 2>&1; then
    7z x -y "$work/$asset" "-o$work/extracted" "cmd_Decompiler/*" >/dev/null
else
    uv run --with py7zr python3 -c "
import py7zr, sys
with py7zr.SevenZipFile(sys.argv[1], 'r') as z:
    z.extractall(path=sys.argv[2])
" "$work/$asset" "$work/extracted"
fi

cp -a "$work/extracted/cmd_Decompiler/." "$work/install/"
chmod +x "$work/install/cmd_Decompiler.exe"
test -f "$work/install/cmd_Decompiler.exe"
mv -- "$work/install" install
echo "Installed 3Dmigoto cmd_Decompiler v${version} in $(pwd)/install"
