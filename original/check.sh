#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

exec python3 - <<'PY'
import hashlib
import json
from pathlib import Path
import sys

root = Path("files")
manifest = json.loads(Path("manifest.json").read_text(encoding="utf-8"))
expected = {entry["path"]: entry for entry in manifest["files"]}
actual = set()
errors = []

if not root.is_dir():
    sys.exit("FAIL: original/files/ is missing")

for path in sorted(root.rglob("*")):
    name = path.relative_to(root).as_posix()
    if path.is_symlink():
        errors.append(f"symbolic link: {name}")
        continue
    if path.is_dir():
        continue
    actual.add(name)
    if name not in expected:
        errors.append(f"unexpected file: {name}")
        continue
    entry = expected[name]
    if path.stat().st_size != entry["size"]:
        errors.append(f"size mismatch: {name}")
        continue
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if digest != entry["sha256"]:
        errors.append(f"SHA-256 mismatch: {name}")

errors.extend(f"missing: {name}" for name in sorted(expected.keys() - actual))
if errors:
    print("\n".join(f"FAIL: {error}" for error in errors), file=sys.stderr)
    sys.exit(1)
print(f"OK: {len(expected)} files; sizes and SHA-256 match.")
PY
