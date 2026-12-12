#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

deno run \
    --config ../../tools/deno/deno.json \
    --allow-read \
    --allow-write \
    --allow-net \
    --allow-run=git,python3 \
    fetch.ts
