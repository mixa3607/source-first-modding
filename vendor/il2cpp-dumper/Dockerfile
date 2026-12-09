FROM mcr.microsoft.com/dotnet/sdk:8.0.428-noble@sha256:3d5cad4bb76fd0130aefd6c629f7267c4aad40cccc86f7fbd1c81e277b58493b AS build
WORKDIR /src
COPY sources/ ./
COPY patches/ /patches/
RUN rm -f .git && for p in /patches/*.patch; do git apply "$p"; done
ARG COMMIT
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish Il2CppDumper/Il2CppDumper.csproj \
    -c Release -f net8.0 -r linux-x64 --self-contained -o /out \
    -p:SourceRevisionId="$COMMIT"

FROM scratch
COPY --from=build /out/ /
