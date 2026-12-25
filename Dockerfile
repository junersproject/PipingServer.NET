# syntax=docker/dockerfile:1

# Native AOT build. The tool is AOT-compatible (PublishAot is set in
# the project), so the final image only needs the native runtime
# dependencies, not the .NET / ASP.NET Core runtime.
# The -aot SDK variant carries the C toolchain Native AOT linking
# needs on Linux, so no apt layer is required.
FROM mcr.microsoft.com/dotnet/sdk:10.0-aot AS build
WORKDIR /src

# Restore layer: only the files that affect restore, so source-only
# changes do not invalidate the NuGet restore cache. TARGETARCH is
# provided by BuildKit (amd64 / arm64); the build stage runs on the
# target platform, so `docker buildx build --platform linux/arm64`
# produces an arm64 image (emulated unless an arm64 builder is used).
ARG TARGETARCH
COPY Directory.Build.props Directory.Build.targets ./
COPY src/Directory.Build.props src/Directory.Build.targets src/
COPY src/PipingServer.AspNetCore/PipingServer.AspNetCore.csproj src/PipingServer.AspNetCore/
COPY src/dotnet-piping-server/dotnet-piping-server.csproj src/dotnet-piping-server/
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    case "$TARGETARCH" in \
      amd64) RID=linux-x64 ;; \
      arm64) RID=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac \
    && dotnet restore src/dotnet-piping-server/dotnet-piping-server.csproj -r "$RID"

COPY CHANGELOG.md ./
COPY src/ src/
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    case "$TARGETARCH" in \
      amd64) RID=linux-x64 ;; \
      arm64) RID=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac \
    && dotnet publish src/dotnet-piping-server/dotnet-piping-server.csproj \
        -c Release --no-restore -r "$RID" -o /app

# runtime-deps carries the native dependencies (libc, OpenSSL,
# ca-certificates, ICU, tzdata) without the .NET runtime.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0
WORKDIR /app
COPY --from=build /app/dotnet-piping-server ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["/app/dotnet-piping-server"]
