#!/usr/bin/env bash
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: win-exe.sh [-t SECONDS] [-C DIR] [--raw] [--] <EXE> [ARGS...]

Run a Windows executable directly from WSL without PowerShell overhead,
with safe NTFS working directory fallback, closed stdin, CRLF stripping,
and a safety timeout.

Options:
  -t SECONDS  Timeout in seconds (default: 30; 0 disables timeout)
  -C DIR      Working directory (WSL or Windows path). If omitted and PWD is
              outside /mnt/*, falls back to /mnt/c to avoid UNC cwd issues.
  --raw       Do not strip CR (\r) from stdout/stderr (use for binary output)
  -h, --help  Show this help

<EXE> may be a WSL path, a Windows path (D:\...\app.exe), or a name on PATH.
EOF
}

timeout_sec=30
workdir=""
raw=0

while (($# > 0)); do
    case "$1" in
        -t)
            (($# >= 2)) || { echo "win-exe.sh: -t requires an argument" >&2; exit 2; }
            timeout_sec="$2"
            shift 2
            ;;
        -C)
            (($# >= 2)) || { echo "win-exe.sh: -C requires an argument" >&2; exit 2; }
            workdir="$2"
            shift 2
            ;;
        --raw)
            raw=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        --)
            shift
            break
            ;;
        -*)
            echo "win-exe.sh: unknown option: $1" >&2
            exit 2
            ;;
        *)
            break
            ;;
    esac
done

if ! [[ "$timeout_sec" =~ ^[0-9]+$ ]]; then
    echo "win-exe.sh: timeout must be a non-negative integer: $timeout_sec" >&2
    exit 2
fi

if (($# == 0)); then
    usage >&2
    exit 2
fi

exe="$1"
shift

if [[ "$exe" =~ ^[A-Za-z]:[\\/] || "$exe" == \\\\* ]]; then
    exe="$(wslpath -u "$exe")"
fi

if [[ -n "$workdir" ]]; then
    if [[ "$workdir" =~ ^[A-Za-z]:[\\/] || "$workdir" == \\\\* ]]; then
        workdir="$(wslpath -u "$workdir")"
    fi
    cd -- "$workdir"
elif [[ "$PWD" != /mnt/* ]]; then
    cd /mnt/c
fi

cmd=("$exe" "$@")
if ((timeout_sec > 0)); then
    cmd=(timeout -k 5 "$timeout_sec" "${cmd[@]}")
fi

if ((raw == 1)); then
    exec "${cmd[@]}" < /dev/null
fi

exec 3> >(tr -d '\r' >&2)
err_pid=$!

rc=0
"${cmd[@]}" < /dev/null 2>&3 | tr -d '\r' || rc="${PIPESTATUS[0]}"

exec 3>&-
wait "$err_pid" 2>/dev/null || true
exit "$rc"
