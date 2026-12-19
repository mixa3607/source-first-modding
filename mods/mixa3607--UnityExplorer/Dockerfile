FROM mcr.microsoft.com/dotnet/sdk:8.0.428-noble AS build
RUN dotnet tool install dotnet-ilrepack --version 2.0.44 --tool-path /tools
WORKDIR /src
COPY sources/ ./
ARG BACKEND=il2cpp
RUN --mount=type=cache,target=/root/.nuget/packages \
    bash -euo pipefail -c ' \
      if [[ "$BACKEND" == "il2cpp" ]]; then \
        dotnet build UniverseLib/src/UniverseLib.csproj -c Release_IL2CPP_Interop_BIE; \
        dotnet build src/UnityExplorer.csproj -c BIE_Unity_Cpp_CoreCLR; \
      elif [[ "$BACKEND" == "mono" ]]; then \
        dotnet build UniverseLib/src/UniverseLib.csproj -c Release_Mono; \
        dotnet build src/UnityExplorer.csproj -c BIE6_Unity_Mono; \
      else \
        echo "Unsupported BACKEND: $BACKEND (expected il2cpp or mono)" >&2; \
        exit 1; \
      fi \
    '
COPY package.sh /package.sh
RUN bash /package.sh "$BACKEND"

FROM scratch
COPY --from=build /payload/ /
