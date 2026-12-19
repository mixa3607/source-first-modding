# shellcheck shell=bash
# Host Linux CLI binaries invoked across toolkit scripts and tools.

check_binaries() {
    section "CLI utilities"

    check_command_group "External CLI tools" \
        7z rg jq rsync diff curl tar

    check_command_group "System & interop utilities" \
        flock iconv base64 timeout sha256sum awk sed grep find tr paste mktemp head tail
}
