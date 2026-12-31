# Local/Compose image, built by docker-compose.yml (single-arch, no Production env, no healthcheck).
# It bundles the DbMigrator alongside the app (published below and run by overriding the entrypoint).
# The release image published to GHCR is the separate root ./Dockerfile, which is multi-arch and adds
# the Production env and healthcheck. The two are intentionally not the same file.
#
# See https://aka.ms/customizecontainer to learn how to customize your debug container and how Visual Studio uses this Dockerfile to build your images for faster debugging.

# This stage is used when running from VS in fast mode (Default for Debug configuration)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
# Install the required dependencies for the service
RUN apt-get update && apt-get install -y --no-install-recommends \
	wget ca-certificates libvulkan1 mesa-vulkan-drivers libgomp1 \
	libjpeg-dev zlib1g-dev libtiff-dev libwebp-dev libopenjp2-7-dev && \
	rm -rf /var/lib/apt/lists/*
ENV Ingest_Upscaler__SelectedDeviceIndex=1
ENV Ingest_Upscaler__PreferredGpuBackend=WebGPU
# configure models save directory
ENV Ingest_Upscaler__ModelsDirectory=/models/MangaJaNai
VOLUME /models
ENV Ingest_ConnectionStrings__DefaultConnection="Data Source=/data/data.db;Pooling=false"
ENV Ingest_ConnectionStrings__LoggingConnection="Data Source=/data/logs.db;Pooling=false"
VOLUME [ "/data" ]
EXPOSE 8080
EXPOSE 8081


# This stage is used to build the service project. It builds on the build host's architecture
# (--platform=$BUILDPLATFORM) like the root Dockerfile, so TARGETARCH is available and cross-arch
# builds work the same way.
#
# TARGETARCH is passed to every restore/publish (-a $TARGETARCH) so restore and publish resolve the
# same RuntimeIdentifier: the csprojs pick the NetVips native package from the RID, so a restore
# without it pulls the all-platform NetVips.Native metapackage and publish would run a second,
# different restore graph. This also makes the publish layer RID-specific.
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
COPY ["src/MangaIngestWithUpscaling/MangaIngestWithUpscaling.csproj", "src/MangaIngestWithUpscaling/"]
COPY ["src/MangaIngestWithUpscaling.Shared/MangaIngestWithUpscaling.Shared.csproj", "src/MangaIngestWithUpscaling.Shared/"]
COPY ["src/MangaIngestWithUpscaling.Data/MangaIngestWithUpscaling.Data.csproj", "src/MangaIngestWithUpscaling.Data/"]
COPY ["src/MangaIngestWithUpscaling.Data.Sqlite/MangaIngestWithUpscaling.Data.Sqlite.csproj", "src/MangaIngestWithUpscaling.Data.Sqlite/"]
COPY ["src/MangaIngestWithUpscaling.Data.Postgres/MangaIngestWithUpscaling.Data.Postgres.csproj", "src/MangaIngestWithUpscaling.Data.Postgres/"]
COPY ["tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj", "tools/MangaIngestWithUpscaling.DbMigrator/"]
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet restore "./src/MangaIngestWithUpscaling/MangaIngestWithUpscaling.csproj" -a $TARGETARCH -p:OnnxRuntimeFlavor=Cpu
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet restore "./tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj" -a $TARGETARCH -p:OnnxRuntimeFlavor=Cpu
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
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet publish "./MangaIngestWithUpscaling.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/publish /p:UseAppHost=false -p:OnnxRuntimeFlavor=Cpu
# SQLite<->PostgreSQL migration CLI. It is framework-dependent (same runtime and shared deps as the
# app), so publishing it into the same image adds only ~0.2 MB. It was once much larger because the
# migrator csproj stripped the web app's bundled Python backend; that backend is gone, so the two now
# overlap almost completely and `cp -rn` only adds the migrator entrypoint. Run it by overriding the
# entrypoint, e.g.:
#   docker run --rm --entrypoint dotnet <image> MangaIngestWithUpscaling.DbMigrator.dll <arguments>
RUN --mount=type=cache,id=nuget-packages,target=/root/.nuget/packages,sharing=locked dotnet publish "/src/tools/MangaIngestWithUpscaling.DbMigrator/MangaIngestWithUpscaling.DbMigrator.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/migrator /p:UseAppHost=false -p:OnnxRuntimeFlavor=Cpu
RUN cp -rn /app/migrator/. /app/publish/

# This stage is used in production or when running from VS in regular mode (Default when not using the Debug configuration)
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "MangaIngestWithUpscaling.dll"]