FROM mcr.microsoft.com/dotnet/sdk:11.0.100-azurelinux3.0-aot@sha256:79d82f1923bab93b3cb580eb7305bc36d607a23ca74f9bf9af3f733e5238ce7b AS build
WORKDIR /src
COPY sources/ ./
ARG COMMIT
RUN --mount=type=cache,target=/root/.nuget/packages \
    rm -f .git \
    && mkdir -p /tmp/home \
    && HOME=/tmp/home NUGET_PACKAGES=/root/.nuget/packages \
       dotnet publish ICSharpCode.ILSpyCmd/ICSharpCode.ILSpyCmd.csproj \
       -c Release -r linux-x64 -p:IlspyCmdRidPackages=true -o /out \
       -p:SourceRevisionId="$COMMIT" \
    && rm -f /out/*.dbg /out/*.pdb

FROM scratch
COPY --from=build /out/ /
