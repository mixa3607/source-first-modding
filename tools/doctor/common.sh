# shellcheck shell=bash
# Shared helpers and counters for tools/doctor.sh.
# Sourced by tools/doctor.sh; not intended to be executed directly.

fails=0
warns=0
section_started=0

section() {
    if (( section_started )); then
        echo
    fi
    section_started=1
    printf '=== %s ===\n' "$1"
}

ok() {
    printf '[OK]   %s\n' "$1"
}

warn() {
    warns=$((warns + 1))
    printf '[WARN] %s\n' "$1"
}

fail() {
    fails=$((fails + 1))
    printf '[FAIL] %s\n' "$1"
}

version_ge() {
    local a b i av bv
    IFS=. read -r -a a <<< "${1%%[-+]*}"
    IFS=. read -r -a b <<< "${2%%[-+]*}"
    for i in 0 1 2; do
        av="${a[$i]:-0}"
        bv="${b[$i]:-0}"
        av="${av//[!0-9]/}"
        bv="${bv//[!0-9]/}"
        av="${av:-0}"
        bv="${bv:-0}"
        if (( 10#$av > 10#$bv )); then
            return 0
        elif (( 10#$av < 10#$bv )); then
            return 1
        fi
    done
    return 0
}

join_by_comma() {
    local first=1 item
    for item in "$@"; do
        if (( first )); then
            printf '%s' "$item"
            first=0
        else
            printf ', %s' "$item"
        fi
    done
}

check_command_group() {
    local label="$1"
    shift
    local missing=()
    local util
    for util in "$@"; do
        if ! command -v "$util" >/dev/null 2>&1; then
            missing+=("$util")
        fi
    done
    if [[ ${#missing[@]} -eq 0 ]]; then
        ok "$label ($(join_by_comma "$@"))"
    else
        fail "Missing $label: ${missing[*]}"
    fi
}
