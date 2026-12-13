FROM mcr.microsoft.com/dotnet/sdk:8.0.428-noble AS build
RUN apt-get update \
    && apt-get install -y --no-install-recommends unzip=6.0-28ubuntu4.1 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY sources/ ./
ARG COMMIT
ARG BACKEND=il2cpp
RUN --mount=type=cache,target=/root/.nuget/packages \
    bash -euo pipefail -c ' \
      if [[ "$BACKEND" == "il2cpp" ]]; then \
        dotnet build Runtimes/Unity/BepInEx.Unity.IL2CPP/BepInEx.Unity.IL2CPP.csproj \
          -c Release -p:BuildDir=/build -p:SolutionDir=/src/ \
          -p:VersionSuffix=dev -p:SourceRevisionId="$COMMIT" -p:RepositoryBranch=master; \
      elif [[ "$BACKEND" == "mono" ]]; then \
        dotnet build Runtimes/Unity/BepInEx.Unity.Mono.Preloader/BepInEx.Unity.Mono.Preloader.csproj \
          -c Release -f net35 -p:BuildDir=/build -p:SolutionDir=/src/ \
          -p:VersionSuffix=dev -p:SourceRevisionId="$COMMIT" -p:RepositoryBranch=master; \
        dotnet build Runtimes/Unity/BepInEx.Unity.Mono/BepInEx.Unity.Mono.csproj \
          -c Release -f net35 -p:BuildDir=/build -p:SolutionDir=/src/ \
          -p:VersionSuffix=dev -p:SourceRevisionId="$COMMIT" -p:RepositoryBranch=master; \
      else \
        echo "Unsupported BACKEND: $BACKEND (expected il2cpp or mono)" >&2; \
        exit 1; \
      fi \
    '
COPY package.sh /package.sh
RUN bash /package.sh "$BACKEND"

FROM scratch
COPY --from=build /payload/ /
