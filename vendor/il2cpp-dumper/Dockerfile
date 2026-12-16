FROM mcr.microsoft.com/dotnet/sdk:8.0.428-noble AS build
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
