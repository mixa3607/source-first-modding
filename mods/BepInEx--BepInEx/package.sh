#!/usr/bin/env bash
set -euo pipefail

backend="${1:-il2cpp}"

# Match the pinned upstream MakeDist task for Unity.{IL2CPP,Mono}-win-x64.
mkdir -p /deps /payload/BepInEx/{core,plugins,patchers}
cd /deps
curl --fail --location --retry 3 --output doorstop.zip \
    https://github.com/NeighTools/UnityDoorstop/releases/download/v4.6.0/doorstop_win_release_4.6.0.zip
unzip -q doorstop.zip -d doorstop
cp doorstop/x64/*.dll doorstop/x64/.doorstop_version /payload/

if [[ "$backend" == "il2cpp" ]]; then
    curl --fail --location --retry 3 --output dobby.zip \
        https://github.com/BepInEx/Dobby/releases/download/v1.0.5/dobby-win.zip
    curl --fail --location --retry 3 --output runtime.zip \
        https://github.com/BepInEx/dotnet-runtime/releases/download/6.0.7/mini-coreclr-Release.zip
    unzip -q dobby.zip -d dobby
    unzip -q runtime.zip 'win-x64/*' -d runtime

    cp /build/Unity.IL2CPP/*.* /payload/BepInEx/core/
    cp dobby/dobby_x64.dll /payload/BepInEx/core/dobby.dll
    cp -a runtime/win-x64 /payload/dotnet
    cp /src/Runtimes/Unity/Doorstop/doorstop_config_il2cpp.ini /payload/doorstop_config.ini
elif [[ "$backend" == "mono" ]]; then
    cp /build/Unity.Mono/*.* /payload/BepInEx/core/
    cp /src/Runtimes/Unity/Doorstop/doorstop_config_mono.ini /payload/doorstop_config.ini
else
    echo "Unsupported backend '$backend' (expected 'il2cpp' or 'mono')." >&2
    exit 1
fi
