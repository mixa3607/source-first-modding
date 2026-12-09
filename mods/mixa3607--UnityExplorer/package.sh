#!/usr/bin/env bash
set -euo pipefail
cd /src

release="Release/UnityExplorer.BepInEx.Unity.IL2CPP.CoreCLR"
payload="/payload/BepInEx/plugins/sinai-dev-UnityExplorer"
mkdir -p "$payload"

# The console compiler and config library must be internalized, as upstream does.
/tools/ilrepack /target:library /internalize /ndebug \
    /lib:lib/net472/BepInEx/build647+ /lib:lib/net6 /lib:lib/interop \
    "/lib:$release" \
    "/out:$payload/UnityExplorer.BIE.Unity.IL2CPP.CoreCLR.dll" \
    "$release/UnityExplorer.BIE.Unity.IL2CPP.CoreCLR.dll" \
    "$release/mcs.dll" "$release/Tomlet.dll"
cp "$release/UniverseLib.BIE.IL2CPP.Interop.dll" "$payload/"
