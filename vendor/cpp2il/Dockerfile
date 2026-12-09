FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble@sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb AS build
WORKDIR /src
COPY sources/ ./
ARG COMMIT
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish Cpp2IL/Cpp2IL.csproj \
    -c Release -f net10.0 -r linux-x64 --self-contained -o /out \
    -p:PublishSingleFile=true -p:VersionSuffix=development \
    -p:SourceRevisionId="$COMMIT"

FROM scratch
COPY --from=build /out/ /
COPY --from=build /src/utils/export_ida_hints.py /
