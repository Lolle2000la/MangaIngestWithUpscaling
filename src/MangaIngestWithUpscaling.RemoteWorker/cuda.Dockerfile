ARG BASE_IMAGE=nvidia/cuda:13.5.1-cudnn-runtime-ubuntu24.04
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

# Stage 1: Build the remote worker
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
WORKDIR /src
COPY ["src/MangaIngestWithUpscaling.RemoteWorker/MangaIngestWithUpscaling.RemoteWorker.csproj", "src/MangaIngestWithUpscaling.RemoteWorker/"]
COPY ["src/MangaIngestWithUpscaling.Shared/MangaIngestWithUpscaling.Shared.csproj", "src/MangaIngestWithUpscaling.Shared/"]
RUN dotnet restore "./src/MangaIngestWithUpscaling.RemoteWorker/MangaIngestWithUpscaling.RemoteWorker.csproj" -p:OnnxRuntimeFlavor=Cuda
COPY . .
WORKDIR "/src/src/MangaIngestWithUpscaling.RemoteWorker"
RUN dotnet build "./MangaIngestWithUpscaling.RemoteWorker.csproj" -c $BUILD_CONFIGURATION -o /app/build -p:OnnxRuntimeFlavor=Cuda

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
RUN dotnet publish "./MangaIngestWithUpscaling.RemoteWorker.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/publish /p:UseAppHost=false /p:PublishAot=false -p:OnnxRuntimeFlavor=Cuda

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
# because only /usr/share/dotnet is copied into the nvidia/cuda base. Without it the worker binds
# Kestrel's default localhost:5000 and the 8080 healthcheck below can never pass.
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
VOLUME /data
ENV ASPNETCORE_ENVIRONMENT=Production

HEALTHCHECK --interval=30s --timeout=3s --start-period=300s --retries=3 \
  CMD wget -qO- http://localhost:8080/health || exit 1

LABEL org.opencontainers.image.source="https://github.com/Lolle2000la/MangaIngestWithUpscaling"
ENTRYPOINT ["dotnet", "MangaIngestWithUpscaling.RemoteWorker.dll"]
