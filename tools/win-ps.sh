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

tools_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

if (($# > 0)); then
    script="$*"
elif [[ ! -t 0 ]]; then
    script="$(cat)"
else
    usage >&2
    exit 2
fi

full_script=$'$ProgressPreference = "SilentlyContinue"\n[Console]::InputEncoding = [System.Text.Encoding]::UTF8\n[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n$OutputEncoding = [System.Text.Encoding]::UTF8\n'"$script"
encoded="$(printf '%s' "$full_script" | iconv -f UTF-8 -t UTF-16LE | base64 -w 0)"

exe_args=(-t "$timeout_sec")
if [[ -n "$workdir" ]]; then
    exe_args+=(-C "$workdir")
fi
if ((raw == 1)); then
    exe_args+=(--raw)
fi

exec "$tools_dir/win-exe.sh" "${exe_args[@]}" -- \
    powershell.exe -NoProfile -NonInteractive -InputFormat None -OutputFormat Text -EncodedCommand "$encoded"
