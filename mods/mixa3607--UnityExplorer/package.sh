#!/usr/bin/env bash
set -euo pipefail
cd /src

backend="${1:-il2cpp}"
payload="/payload/BepInEx/plugins/sinai-dev-UnityExplorer"
mkdir -p "$payload"

if [[ "$backend" == "il2cpp" ]]; then
    release="Release/UnityExplorer.BepInEx.Unity.IL2CPP.CoreCLR"
    # The console compiler and config library must be internalized, as upstream does.
    /tools/ilrepack /target:library /internalize /ndebug \
        /lib:lib/net472/BepInEx/build647+ /lib:lib/net6 /lib:lib/interop \
        "/lib:$release" \
        "/out:$payload/UnityExplorer.BIE.Unity.IL2CPP.CoreCLR.dll" \
        "$release/UnityExplorer.BIE.Unity.IL2CPP.CoreCLR.dll" \
        "$release/mcs.dll" "$release/Tomlet.dll"
    cp "$release/UniverseLib.BIE.IL2CPP.Interop.dll" "$payload/"
elif [[ "$backend" == "mono" ]]; then
    release="Release/UnityExplorer.BepInEx6.Unity.Mono"
    /tools/ilrepack /target:library /internalize /ndebug \
        /lib:lib/net35/BepInEx/build647+ /lib:lib/net35 \
        "/lib:$release" \
        "/out:$payload/UnityExplorer.BIE6.Unity.Mono.dll" \
        "$release/UnityExplorer.BIE6.Unity.Mono.dll" \
        "$release/mcs.dll" "$release/Tomlet.dll"
    cp "$release/UniverseLib.Mono.dll" "$payload/"
else
    echo "Unsupported backend '$backend' (expected 'il2cpp' or 'mono')." >&2
    exit 1
fi
