ARG BASE_IMAGE=nvidia/cuda:13.5.0-cudnn-runtime-ubuntu24.04
# The devel image builds libavifgpu.so (native/av1gpu); only the shared library
# reaches the final image.  AV1GPU_CUDA_ARCHITECTURES is the CUDA architecture
# list for that build; the default 89 targets the NAS's Ada GPU (RTX 2000 Ada).
# Other GPUs need an explicit --build-arg AV1GPU_CUDA_ARCHITECTURES=<arch>
# (e.g. Blackwell RTX 50 series = 120): without a matching kernel image
# avifgpu_probe returns UNSUPPORTED and the app falls back to NetVips.
# AV1GPU_BUILD_JOBS caps its parallelism (k_recon's units peak at ~18 GB RSS).
ARG CUDA_DEVEL_IMAGE=nvidia/cuda:13.5.1-devel-ubuntu24.04
ARG AV1GPU_CUDA_ARCHITECTURES=89
ARG AV1GPU_BUILD_JOBS=3

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS dotnet-runtime

# Stage 1: Build service
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
WORKDIR /src
COPY ["src/MangaIngestWithUpscaling/MangaIngestWithUpscaling.csproj", "src/MangaIngestWithUpscaling/"]
COPY ["src/MangaIngestWithUpscaling.Shared/MangaIngestWithUpscaling.Shared.csproj", "src/MangaIngestWithUpscaling.Shared/"]
COPY ["src/MangaIngestWithUpscaling.Data/MangaIngestWithUpscaling.Data.csproj", "src/MangaIngestWithUpscaling.Data/"]
COPY ["src/MangaIngestWithUpscaling.Data.Sqlite/MangaIngestWithUpscaling.Data.Sqlite.csproj", "src/MangaIngestWithUpscaling.Data.Sqlite/"]
COPY ["src/MangaIngestWithUpscaling.Data.Postgres/MangaIngestWithUpscaling.Data.Postgres.csproj", "src/MangaIngestWithUpscaling.Data.Postgres/"]
COPY ["tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj", "tools/MangaIngestWithUpscaling.DbMigrator/"]
RUN dotnet restore "./src/MangaIngestWithUpscaling/MangaIngestWithUpscaling.csproj" -p:OnnxRuntimeFlavor=Cuda
RUN dotnet restore "./tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj" -p:OnnxRuntimeFlavor=Cuda
COPY . .
WORKDIR "/src/src/MangaIngestWithUpscaling"
RUN dotnet build "./MangaIngestWithUpscaling.csproj" -c $BUILD_CONFIGURATION -o /app/build -p:OnnxRuntimeFlavor=Cuda

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./MangaIngestWithUpscaling.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/publish /p:UseAppHost=false -p:OnnxRuntimeFlavor=Cuda
RUN dotnet publish "/src/tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/migrator /p:UseAppHost=false -p:OnnxRuntimeFlavor=Cuda
RUN cp -rn /app/migrator/. /app/publish/

# Stage: build libavifgpu.so — the on-device AVIF page encoder (pinned av1gpu
# v0.14.0 + native/av1gpu/wrapper).  Everything here stays out of the final
# image; only the shared library is copied across.
FROM ${CUDA_DEVEL_IMAGE} AS av1gpu-build
RUN apt-get update && apt-get install -y --no-install-recommends \
    build-essential cmake ninja-build pkg-config \
    libjpeg-turbo8-dev libpng-dev libwebp-dev \
    ca-certificates curl patch && \
    rm -rf /var/lib/apt/lists/*
COPY native/av1gpu /opt/av1gpu
ARG AV1GPU_CUDA_ARCHITECTURES
ENV AV1GPU_CUDA_ARCHITECTURES=${AV1GPU_CUDA_ARCHITECTURES}
ARG AV1GPU_BUILD_JOBS
ENV AV1GPU_BUILD_JOBS=${AV1GPU_BUILD_JOBS}
RUN bash /opt/av1gpu/build.sh /opt/av1gpu-src /opt/av1gpu-build /out

FROM ${BASE_IMAGE} AS final
WORKDIR /app

# Copy .NET 10 runtime
COPY --from=dotnet-runtime /usr/share/dotnet /usr/share/dotnet
ENV DOTNET_ROOT=/usr/share/dotnet
ENV PATH="/usr/share/dotnet:${PATH}"

# The aspnet base image sets ASPNETCORE_HTTP_PORTS=8080, but its environment is not inherited here
# because only /usr/share/dotnet is copied into the nvidia/cuda base. Set it explicitly so this
# image matches the CPU image; Program.cs binds 8080 explicitly, which overrides it anyway.
ENV ASPNETCORE_HTTP_PORTS=8080

# Install dependencies for NetVips, .NET globalization, and the WebGPU/Vulkan fallback
RUN apt-get update && apt-get install -y --no-install-recommends \
    wget ca-certificates libicu-dev libvulkan1 mesa-vulkan-drivers libgomp1 \
    libjpeg-dev zlib1g-dev libtiff-dev libwebp-dev libopenjp2-7-dev && \
    rm -rf /var/lib/apt/lists/*

COPY --from=publish /app/publish .

# The on-device AVIF page encoder: the managed worker P/Invokes avifgpu_* from
# /app/libavifgpu.so (libcudart.so.13 and libstdc++6 are in this runtime image).
COPY --from=av1gpu-build --chmod=0644 /out/libavifgpu.so /app/libavifgpu.so

ENV Ingest_Upscaler__SelectedDeviceIndex=1
ENV Ingest_Upscaler__PreferredGpuBackend=CUDA
ENV Ingest_Upscaler__ModelsDirectory=/models/MangaJaNai
VOLUME /models
ENV Ingest_ConnectionStrings__DefaultConnection="Data Source=/data/data.db;Pooling=false"
ENV Ingest_ConnectionStrings__LoggingConnection="Data Source=/data/logs.db;Pooling=false"
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
EXPOSE 8081
VOLUME [ "/data" ]

HEALTHCHECK --interval=30s --timeout=3s --start-period=300s --retries=3 \
  CMD wget -qO- http://localhost:8080/health || exit 1

LABEL org.opencontainers.image.source="https://github.com/Lolle2000la/MangaIngestWithUpscaling"
ENTRYPOINT ["dotnet", "MangaIngestWithUpscaling.dll"]
