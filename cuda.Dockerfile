ARG BASE_IMAGE=nvidia/cuda:13.5.1-cudnn-runtime-ubuntu24.04
# This image ships a prebuilt portable libavifgpu.so from a pinned GitHub release
# instead of compiling CUDA during the image build.  The release is built from
# https://github.com/Lolle2000la/MangaIngestWithUpscaling.AvifGpu (also the
# native/av1gpu submodule) with cubins for sm_75/80/90/100/110/120
# (binary-compatible within a major) plus compute_120 PTX, so it works on any
# GPU the CUDA 13.5 toolkit supports.  AV1GPU_LIB_URL / AV1GPU_LIB_SHA256
# override the pin for a custom build; without a matching kernel image
# avifgpu_probe returns UNSUPPORTED and the app falls back to NetVips.
# linux/amd64 only (ONNX Runtime Gpu ships linux-x64 native payload only, hence
# no arm64 CUDA image).

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS dotnet-runtime

# Stage 1: Build service
#
# TARGETARCH is passed explicitly to every restore/publish (-a $TARGETARCH) so restore and publish
# resolve the same RuntimeIdentifier: the csprojs pick the NetVips native package from the RID, so a
# restore without it pulls the all-platform NetVips.Native metapackage and publish then has to run a
# second, different restore graph.
#
# The NuGet global-packages folder is a BuildKit cache mount shared by restore and publish (same id
# across stages), so the ~1.5 GB package folder is not written into image layers. When a restore RUN
# is reused from the layer cache on a fresh runner the mount is empty; publish runs without
# --no-restore, and NuGet re-downloads any package missing from the mount (it checks every expected
# package file before considering the restore a no-op), so the cache repopulates even when the
# restore layer was cached.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
WORKDIR /src
# global.json pins the SDK, so it must be present for restore as well as for publish.
COPY ["global.json", "global.json"]
COPY ["src/MangaIngestWithUpscaling/MangaIngestWithUpscaling.csproj", "src/MangaIngestWithUpscaling/"]
COPY ["src/MangaIngestWithUpscaling.Shared/MangaIngestWithUpscaling.Shared.csproj", "src/MangaIngestWithUpscaling.Shared/"]
COPY ["src/MangaIngestWithUpscaling.Data/MangaIngestWithUpscaling.Data.csproj", "src/MangaIngestWithUpscaling.Data/"]
COPY ["src/MangaIngestWithUpscaling.Data.Sqlite/MangaIngestWithUpscaling.Data.Sqlite.csproj", "src/MangaIngestWithUpscaling.Data.Sqlite/"]
COPY ["src/MangaIngestWithUpscaling.Data.Postgres/MangaIngestWithUpscaling.Data.Postgres.csproj", "src/MangaIngestWithUpscaling.Data.Postgres/"]
COPY ["tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj", "tools/MangaIngestWithUpscaling.DbMigrator/"]
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet restore "./src/MangaIngestWithUpscaling/MangaIngestWithUpscaling.csproj" -a $TARGETARCH -p:OnnxRuntimeFlavor=Cuda
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet restore "./tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj" -a $TARGETARCH -p:OnnxRuntimeFlavor=Cuda
# Only the projects the app and migrator reference are copied, not the whole context. `.git` is
# included because the SDK reads HEAD/refs/packed-refs (the only files .dockerignore lets through)
# to stamp SourceRevisionId into AssemblyInformationalVersion. Its HEAD changes every commit, so the
# layers from this COPY down (and the publish layer) invalidate per commit while the restore layer
# above, keyed on the csproj files, stays cached.
COPY ["src/MangaIngestWithUpscaling", "src/MangaIngestWithUpscaling"]
COPY ["src/MangaIngestWithUpscaling.Shared", "src/MangaIngestWithUpscaling.Shared"]
COPY ["src/MangaIngestWithUpscaling.Data", "src/MangaIngestWithUpscaling.Data"]
COPY ["src/MangaIngestWithUpscaling.Data.Sqlite", "src/MangaIngestWithUpscaling.Data.Sqlite"]
COPY ["src/MangaIngestWithUpscaling.Data.Postgres", "src/MangaIngestWithUpscaling.Data.Postgres"]
COPY ["tools/MangaIngestWithUpscaling.DbMigrator", "tools/MangaIngestWithUpscaling.DbMigrator"]
COPY [".git", ".git"]
WORKDIR "/src/src/MangaIngestWithUpscaling"

# This stage is used to publish the service project to be copied to the final stage. There is no
# separate `dotnet build`: its /app/build output was never consumed, and publish compiles anyway.
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet publish "./MangaIngestWithUpscaling.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/publish /p:UseAppHost=false -p:OnnxRuntimeFlavor=Cuda
# SQLite<->PostgreSQL migration CLI. It is framework-dependent (same runtime and shared deps as the
# app), so publishing it into the same image adds only ~0.2 MB. It was once much larger because the
# migrator csproj stripped the web app's bundled Python backend; that backend is gone, so the two
# now overlap almost completely and `cp -rn` only adds the migrator entrypoint. Run it by overriding
# the entrypoint, e.g.:
#   docker run --rm --entrypoint dotnet <image> MangaIngestWithUpscaling.DbMigrator.dll <arguments>
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet publish "/src/tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/migrator /p:UseAppHost=false -p:OnnxRuntimeFlavor=Cuda
RUN cp -rn /app/migrator/. /app/publish/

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

# The on-device AVIF page encoder: a prebuilt portable libavifgpu.so from the
# pinned release (the managed worker P/Invokes avifgpu_* from
# /app/libavifgpu.so; libcudart.so.13 and libstdc++6 are in this runtime image).
# The SHA-256 check fails the build on a mismatch; override both ARGs to use a
# custom build.  This layer is kept before the app copy so app source changes
# do not re-download the ~111 MiB library.
ARG AV1GPU_LIB_URL=https://github.com/Lolle2000la/MangaIngestWithUpscaling.AvifGpu/releases/download/v1.0.0/libavifgpu.so
ARG AV1GPU_LIB_SHA256=c27cc9b47b628969662150e7fa6d3b02c54f112c3591f19069ddf836118f6a45
RUN set -eu; \
    wget -nv -O /tmp/libavifgpu.so "${AV1GPU_LIB_URL}" && \
    echo "${AV1GPU_LIB_SHA256}  /tmp/libavifgpu.so" | sha256sum --check --strict && \
    install -m 0644 /tmp/libavifgpu.so /app/libavifgpu.so && \
    rm -f /tmp/libavifgpu.so

# Fail the build if the prebuilt library cannot resolve against this runtime
# image — e.g. a CUDA major bump changes libcudart.so's SONAME, or the pinned
# release was built for a newer toolkit.  `ldd -r` also resolves symbols, and
# it can exit 0 in trace mode, so parse its output.  No GPU is needed: the
# library links `libcudart` only, not the driver (`libcuda.so.1`); if a future
# build starts linking the driver, filter the `libcuda.so.1 => not found` line
# (or check against a `-devel` image's stub) instead of adding a libcuda stub to
# the final image.
RUN set -eu; \
    out=$(ldd -r /app/libavifgpu.so 2>&1 || true); \
    printf '%s\n' "$out"; \
    bad=$(printf '%s\n' "$out" \
        | grep -E 'not found|undefined symbol:' \
        | grep -vE '^[[:space:]]*libcuda\.so(\.[0-9]+)* => not found' || true); \
    if [ -n "$bad" ]; then \
        printf 'libavifgpu.so has unresolved dependencies against this runtime image:\n%s\n' "$bad" >&2; \
        exit 1; \
    fi

COPY --from=publish /app/publish .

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
