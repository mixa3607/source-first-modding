#!/usr/bin/env bash
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: win-ps.sh [-t SECONDS] [-C DIR] [--raw] [--] [COMMAND]

Run a Windows PowerShell command or script from WSL with UTF-8 output,
UTF-16LE -EncodedCommand transport (no quoting bugs), CRLF stripping,
and a safety timeout.

Options:
  -t SECONDS  Timeout in seconds (default: 30; 0 disables timeout)
  -C DIR      Working directory before running (WSL or Windows path)
  --raw       Do not strip CR (\r) from stdout/stderr
  -h, --help  Show this help

If COMMAND is omitted, the PowerShell script is read from stdin (e.g. <<'EOF').
EOF
}

timeout_sec=30
workdir=""
raw=0

while (($# > 0)); do
    case "$1" in
        -t)
            (($# >= 2)) || { echo "win-ps.sh: -t requires an argument" >&2; exit 2; }
            timeout_sec="$2"
            shift 2
            ;;
        -C)
            (($# >= 2)) || { echo "win-ps.sh: -C requires an argument" >&2; exit 2; }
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
            echo "win-ps.sh: unknown option: $1" >&2
            exit 2
            ;;
        *)
            break
            ;;
    esac
done

if ! [[ "$timeout_sec" =~ ^[0-9]+$ ]]; then
    echo "win-ps.sh: timeout must be a non-negative integer: $timeout_sec" >&2
    exit 2
fi

if (($# > 0)); then
    script="$*"
elif [[ ! -t 0 ]]; then
    script="$(cat)"
else
    usage >&2
    exit 2
fi

if [[ -n "$workdir" ]]; then
    if [[ "$workdir" =~ ^[A-Za-z]:[\\/] || "$workdir" == \\\\* ]]; then
        workdir="$(wslpath -u "$workdir")"
    fi
    cd -- "$workdir"
fi

full_script=$'$ProgressPreference = "SilentlyContinue"\n[Console]::InputEncoding = [System.Text.Encoding]::UTF8\n[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n$OutputEncoding = [System.Text.Encoding]::UTF8\n'"$script"
encoded="$(printf '%s' "$full_script" | iconv -f UTF-8 -t UTF-16LE | base64 -w 0)"

cmd=(powershell.exe -NoProfile -NonInteractive -InputFormat None -OutputFormat Text -EncodedCommand "$encoded")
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
