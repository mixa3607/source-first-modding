FROM mcr.microsoft.com/dotnet/sdk:8.0.428-noble AS build
RUN apt-get update \
    && apt-get install -y --no-install-recommends unzip=6.0-28ubuntu4.1 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY sources/ ./
ARG COMMIT
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet build Runtimes/Unity/BepInEx.Unity.IL2CPP/BepInEx.Unity.IL2CPP.csproj \
    -c Release -p:BuildDir=/build -p:SolutionDir=/src/ \
    -p:VersionSuffix=dev -p:SourceRevisionId="$COMMIT" -p:RepositoryBranch=master
COPY package.sh /package.sh
RUN bash /package.sh

FROM scratch
COPY --from=build /payload/ /
