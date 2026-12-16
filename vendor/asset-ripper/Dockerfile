FROM mcr.microsoft.com/dotnet/sdk:11.0.100-azurelinux3.0-aot AS build
WORKDIR /src
COPY sources/ ./
ARG COMMIT
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish Source/AssetRipper.GUI.Free/AssetRipper.GUI.Free.csproj \
    -c Release -r linux-x64 -o /out -p:SourceRevisionId="$COMMIT" \
    -p:StripSymbols=true \
    && rm -f /out/*.dbg /out/*.pdb

FROM scratch
COPY --from=build /out/ /
