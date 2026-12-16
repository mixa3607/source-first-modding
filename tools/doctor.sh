#!/usr/bin/env bash
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: ./tools/doctor.sh

Check Windows + WSL2 host prerequisites, CLI binaries, repository onboarding
state, pinned vendor tools, IDA Pro MCP reachability, and matching Unity Editor.

Exit codes:
  0  All hard host prerequisites are present (warnings may still be reported).
  1  One or more hard host prerequisites are missing.
EOF
}

case "${1:-}" in
    -h|--help)
        usage
        exit 0
        ;;
    "")
        ;;
    *)
        echo "Unknown argument: $1" >&2
        usage >&2
        exit 2
        ;;
esac

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$tools_dir/.." && pwd)"
doctor_dir="$tools_dir/doctor"

# shellcheck source=doctor/common.sh
source "$doctor_dir/common.sh"
# shellcheck source=doctor/host.sh
source "$doctor_dir/host.sh"
# shellcheck source=doctor/toolchains.sh
source "$doctor_dir/toolchains.sh"
# shellcheck source=doctor/binaries.sh
source "$doctor_dir/binaries.sh"
# shellcheck source=doctor/repo.sh
source "$doctor_dir/repo.sh"
# shellcheck source=doctor/vendor.sh
source "$doctor_dir/vendor.sh"

check_host
check_toolchains
check_binaries
check_repo
check_vendor

echo
printf 'Summary: %d failed, %d warnings\n' "$fails" "$warns"
if [[ "$fails" -gt 0 ]]; then
    exit 1
fi
