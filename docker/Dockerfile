ARG LMM_RUNTIME_IMAGE=lmm-server-runtime:ffmpeg-current
FROM ${LMM_RUNTIME_IMAGE} AS runtime
ARG LMM_RUNTIME_LOCK=debian-bookworm-ffmpeg-20261028
LABEL org.opencontainers.image.title="Local Media Manager Server runtime" \
      org.opencontainers.image.description="Pinned Debian/glibc runtime with curl, FFmpeg and fonts" \
      org.opencontainers.image.version="$LMM_RUNTIME_LOCK"

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props VERSION ./
COPY backend/LocalMediaManager.Bridge/LocalMediaManager.Bridge.csproj backend/LocalMediaManager.Bridge/
COPY backend/LocalMediaManager.Migration/LocalMediaManager.Migration.csproj backend/LocalMediaManager.Migration/
RUN dotnet restore backend/LocalMediaManager.Bridge/LocalMediaManager.Bridge.csproj --disable-parallel
COPY backend/LocalMediaManager.Migration/ backend/LocalMediaManager.Migration/
COPY backend/LocalMediaManager.Bridge/ backend/LocalMediaManager.Bridge/
RUN dotnet publish backend/LocalMediaManager.Bridge/LocalMediaManager.Bridge.csproj -c Release -r linux-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -p:PublishReadyToRun=true -o /out \
    && rm -f /out/*.pdb /out/*.lib
RUN dotnet publish backend/LocalMediaManager.Migration/LocalMediaManager.Migration.csproj -c Release -r linux-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -p:PublishReadyToRun=true -o /migration \
    && rm -f /migration/*.pdb /migration/*.lib

FROM runtime AS final
ARG SOURCE_REVISION=unknown
ARG RELEASE_VERSION=unknown
ARG DEV_BUILD_TAG=""
ARG LMM_RUNTIME_LOCK=debian-bookworm-ffmpeg-20261028
LABEL org.opencontainers.image.source="https://github.com/xiaoxuan19911030-commits/LocalMediaManager" \
      org.opencontainers.image.revision=$SOURCE_REVISION \
      org.opencontainers.image.version=$RELEASE_VERSION \
      org.opencontainers.image.base.version=$LMM_RUNTIME_LOCK
ENV LMM_SOURCE_REVISION=$SOURCE_REVISION \
    LMM_DEV_BUILD_TAG=$DEV_BUILD_TAG
WORKDIR /app
COPY --from=build /out/ ./
COPY --from=build /migration/ /migration/
COPY docker/entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh
ENV ASPNETCORE_URLS=http://0.0.0.0:47831 \
    LMM_BRIDGE_URL=http://0.0.0.0:47831 \
    LMM_LEGACY_ROOT=/data \
    LMM_MODEL_ROOT=/models \
    TMPDIR=/cache \
    ASPNETCORE_TEMP=/cache \
    DOTNET_GCDynamicAdaptationMode=1 \
    DOTNET_GCConserveMemory=5
VOLUME ["/data", "/models", "/cache"]
EXPOSE 47831
ENTRYPOINT ["/entrypoint.sh"]
