# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed

- The `Dockerfile` now publishes the Native AOT executable and runs
  it on the `runtime-deps` base image instead of shipping the
  framework-dependent build on the ASP.NET Core runtime image, so
  the image is much smaller and starts faster. Restore is a separate
  cached layer, `linux/amd64` and `linux/arm64` builds are
  supported, and CI builds and smoke-tests the image.

### Fixed

- `dotnet-piping-server` no longer watches `appsettings.json` for
  changes. Launching it from a huge directory could delay startup by
  seconds while the config reload watcher scanned the directory
  tree. The file is still read once at startup; only the watching
  is off.
- Release workflow: creating the GitHub Release is now a separate job
  from package publishing, retried with backoff, and can be re-run on
  its own (failed-job re-run, or `workflow_dispatch` with
  `release_only=true`) without staging the NuGet packages again. This
  addresses the v1.0.0 run, where the release asset upload failed with
  HTTP 404 after staging had already succeeded and the release had to
  be created by hand.

## [1.0.0] - 2026-12-24

First stable release of PipingServer.NET, a .NET port of
[piping-server](https://github.com/nwtgck/piping-server): streaming data
transfer over pure HTTP/HTTPS, with no storage. A sender and receiver(s)
meet at the same path, and the data flows through as-is.

### Added

- `PipingServer.AspNetCore` library package (net10.0):
  - `AddPipingServer()` / `MapPipingServer()` extension methods, placed in
    the conventional `Microsoft.Extensions.DependencyInjection` /
    `Microsoft.AspNetCore.Builder` namespaces, so no extra `using` is
    needed. Options are configured through `PipingServerOptions`.
  - Rendezvous and fan-out core built on `PipeReader` / `PipeWriter`:
    the request body streams directly to every receiver's response body
    with backpressure from the slowest receiver, and nothing is stored
    or buffered as a whole.
  - Multiple receivers with the `?n=` query parameter.
  - `multipart/form-data` upload support (the first part is transferred).
  - Header forwarding from sender to receivers: `Content-Length`,
    `Content-Type`, `Content-Disposition`, and `X-Piping` (omitted when
    the sender did not send it).
  - Reserved paths compatible with upstream piping-server: `/`,
    `/help`, `/version`, `/noscript`, and `/favicon.ico` (204).
  - `OPTIONS` handling and CORS headers, including private-network
    access.
  - Case-sensitive paths, percent-decoded path matching, and multiple
    mounts kept in separate namespaces.
- `dotnet-piping-server` self-host command package (command name
  `piping-server`), with upstream-compatible CLI options, runnable via
  `dotnet tool install` or `dnx`:
  - RID-specific Native AOT packages with a standalone executable that
    needs no .NET runtime: `dotnet-piping-server.win-x64`,
    `dotnet-piping-server.linux-x64`, `dotnet-piping-server.osx-x64`,
    and `dotnet-piping-server.osx-arm64`, selected automatically by
    the RID pointer package.
  - Portable `dotnet-piping-server.any` package as the fallback for
    other platforms.
  - Standalone executables are also attached to the GitHub Release.

[Unreleased]: https://github.com/junersproject/PipingServer.NET/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/junersproject/PipingServer.NET/releases/tag/v1.0.0
