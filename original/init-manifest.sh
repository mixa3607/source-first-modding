#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
here="$PWD"

force=0
for arg in "$@"; do
    case "$arg" in
        --force)
            force=1
            ;;
        -h|--help)
            echo "Usage: ./original/init-manifest.sh [--force]"
            echo "Generate original/manifest.json from original/files/."
            exit 0
            ;;
        *)
            echo "Unknown argument: $arg" >&2
            exit 2
            ;;
    esac
done

if [[ -e "$here/manifest.json" && "$force" -ne 1 ]]; then
    echo "original/manifest.json already exists; pass --force only when explicitly replacing the baseline." >&2
    exit 1
fi

exec python3 - "$here/files" "$here/manifest.json" <<'PY'
import hashlib
import json
import os
from pathlib import Path
import sys

files_dir = Path(sys.argv[1])
manifest_path = Path(sys.argv[2])

if not files_dir.is_dir():
    sys.exit("FAIL: original/files/ is missing")

entries = []
for path in sorted(files_dir.rglob("*"), key=lambda p: p.relative_to(files_dir).as_posix()):
    rel = path.relative_to(files_dir).as_posix()
    if path.is_symlink():
        sys.exit(f"FAIL: symbolic link not allowed in baseline: {rel}")
    if path.is_dir():
        continue
    if not path.is_file():
        sys.exit(f"FAIL: non-regular file not allowed in baseline: {rel}")
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    entries.append({
        "path": rel,
        "size": path.stat().st_size,
        "sha256": digest,
    })

if not entries:
    sys.exit("FAIL: original/files/ contains no files")

manifest = {
    "algorithm": "sha256",
    "files": entries,
}

tmp_path = manifest_path.with_suffix(".json.tmp")
tmp_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
os.replace(tmp_path, manifest_path)
print(f"OK: wrote {manifest_path} ({len(entries)} files).")
PY
