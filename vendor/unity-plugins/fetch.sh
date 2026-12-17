#!/usr/bin/env bash
set -euo pipefail
script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$script_dir/../.." && pwd)"

exec "$repo_root/tools/sfm-tools.sh" unity fetch-plugins --repo-root "$repo_root" "$@"
