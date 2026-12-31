FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends \
    wget ca-certificates libvulkan1 mesa-vulkan-drivers libgomp1 \
    libjpeg-dev zlib1g-dev libtiff-dev libwebp-dev libopenjp2-7-dev && \
    rm -rf /var/lib/apt/lists/*
ENV Ingest_Upscaler__SelectedDeviceIndex=1
ENV Ingest_Upscaler__PreferredGpuBackend=WebGPU

# TARGETARCH is passed to restore as well as publish (-a $TARGETARCH) so both resolve the same
# RuntimeIdentifier; the worker csproj defaults RuntimeIdentifier to linux-x64, so without it a
# linux/arm64 restore would resolve the wrong RID and publish would run a second restore graph.
#
# The NuGet global-packages folder is a BuildKit cache mount shared by restore and publish (same id
# across stages), keeping the ~1.5 GB package folder out of image layers and the GHA cache export.
# When a restore RUN is reused from the layer cache on a fresh runner the mount is empty; publish
# runs without --no-restore and NuGet re-downloads any package missing from the mount (it checks
# every expected package file before treating restore as a no-op), so the cache repopulates.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
WORKDIR /src
# global.json pins the SDK, so it must be present for restore as well as for publish.
COPY ["global.json", "global.json"]
COPY ["src/MangaIngestWithUpscaling.RemoteWorker/MangaIngestWithUpscaling.RemoteWorker.csproj", "src/MangaIngestWithUpscaling.RemoteWorker/"]
COPY ["src/MangaIngestWithUpscaling.Shared/MangaIngestWithUpscaling.Shared.csproj", "src/MangaIngestWithUpscaling.Shared/"]
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet restore "./src/MangaIngestWithUpscaling.RemoteWorker/MangaIngestWithUpscaling.RemoteWorker.csproj" -a $TARGETARCH -p:OnnxRuntimeFlavor=Cpu
# Only what the worker builds is copied, not the whole context: the worker project, the Shared
# project it references, and the proto it compiles (../MangaIngestWithUpscaling/protos). `.git` is
# included because the SDK reads HEAD/refs/packed-refs (the only files .dockerignore lets through)
# to stamp SourceRevisionId into AssemblyInformationalVersion, which EngineIdentity hashes. Its HEAD
# changes every commit, so the layers from this COPY down (and the publish layer) invalidate per
# commit while the restore layer above, keyed on the csproj files, stays cached.
COPY ["src/MangaIngestWithUpscaling.RemoteWorker", "src/MangaIngestWithUpscaling.RemoteWorker"]
COPY ["src/MangaIngestWithUpscaling.Shared", "src/MangaIngestWithUpscaling.Shared"]
COPY ["src/MangaIngestWithUpscaling/protos", "src/MangaIngestWithUpscaling/protos"]
COPY [".git", ".git"]
WORKDIR "/src/src/MangaIngestWithUpscaling.RemoteWorker"

# There is no separate `dotnet build`: its /app/build output was never consumed, and publish compiles
# anyway.
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet publish "./MangaIngestWithUpscaling.RemoteWorker.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/publish /p:UseAppHost=false /p:PublishAot=false -p:OnnxRuntimeFlavor=Cpu

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENV Ingest_Upscaler__ModelsDirectory=/models/MangaJaNai
VOLUME /models
VOLUME /data
ENV ASPNETCORE_ENVIRONMENT=Production

HEALTHCHECK --interval=30s --timeout=3s --start-period=300s --retries=3 \
  CMD wget -qO- http://localhost:8080/health || exit 1

LABEL org.opencontainers.image.source="https://github.com/Lolle2000la/MangaIngestWithUpscaling"
ENTRYPOINT ["dotnet", "MangaIngestWithUpscaling.RemoteWorker.dll"]
