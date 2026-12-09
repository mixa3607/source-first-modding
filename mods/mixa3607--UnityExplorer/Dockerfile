FROM mcr.microsoft.com/dotnet/sdk:8.0.428-noble AS build
RUN dotnet tool install dotnet-ilrepack --version 2.0.44 --tool-path /tools
WORKDIR /src
COPY sources/ ./
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet build UniverseLib/src/UniverseLib.csproj -c Release_IL2CPP_Interop_BIE
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet build src/UnityExplorer.csproj -c BIE_Unity_Cpp_CoreCLR
COPY package.sh /package.sh
RUN bash /package.sh

FROM scratch
COPY --from=build /payload/ /
