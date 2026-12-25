# PipingServer.NET

Streaming data transfer over pure HTTP/HTTPS: a .NET implementation of
[piping-server](https://github.com/nwtgck/piping-server). A sender
`POST`/`PUT`s to a path, receivers `GET` the same path, and the server
streams the body through **without storing it** — whichever side connects
first waits for the other, and once both are connected the data flows
directly from the sender to the receivers. Infinite streams work, and the
slowest receiver applies backpressure to the sender.

```bash
# Send
echo 'hello, world' | curl -T - https://example.com/hello
# Get
curl https://example.com/hello
```

Paths can be anything (`/mypath`, `/mypath/123/`) and are case-sensitive.
Use `?n=3` on both sides for three receivers. Sender headers
`Content-Type`, `Content-Length`, `Content-Disposition` and `X-Piping`
are forwarded to receivers; `multipart/form-data` uploads transfer their
first part. Reserved paths: `/` (Web UI), `/noscript`, `/version`,
`/help`, `/favicon.ico`, `/robots.txt`. The API follows upstream
piping-server.

This project started in 2019 as a way to study WCF by porting
piping-server (see the
[Qiita article](https://qiita.com/juner/items/35732712109a5cd27736)),
moved to ASP.NET Core, was set aside, and has been rebuilt as the two
pieces below.

## Self-host with the command

```bash
dnx dotnet-piping-server
# or: dotnet tool install -g dotnet-piping-server && piping-server
```

On win-x64, linux-x64, osx-x64 and osx-arm64 this installs a Native
AOT build (no .NET runtime needed to run it); other platforms get the
portable build. Installing via `dnx` / `dotnet tool install` needs
the .NET 10 SDK or later. Standalone executables for those platforms
are also attached to each
[GitHub Release](https://github.com/junersproject/PipingServer.NET/releases)
(on Unix, `chmod +x` after downloading; the macOS binaries are not
notarized, so Gatekeeper may need a manual allow).

Then open <http://localhost:8080> or use `curl` against it. Options are
compatible with upstream piping-server:

```
Options:
  --help          Show help                                            [boolean]
  --version       Show version number                                  [boolean]
  --host          Bind address (e.g. 127.0.0.1, ::1)                    [string]
  --http-port     Port of HTTP server                            [default: 8080]
  --enable-https  Enable HTTPS                        [boolean] [default: false]
  --https-port    Port of HTTPS server                                  [number]
  --key-path      Private key path                                      [string]
  --crt-path      Certification path                                    [string]
```

HTTPS runs in parallel with HTTP (no redirect), using a PEM certificate
and key:

```bash
piping-server --enable-https --https-port 8443 \
  --key-path key.pem --crt-path crt.pem
```

A `Dockerfile` is included (`docker build -t piping-server .` then
`docker run -p 8080:8080 piping-server`). The image contains the
Native AOT executable on the `runtime-deps` base (no .NET runtime),
runs as a non-root user, and takes the same CLI options
(`docker run -p 8080:8080 piping-server --http-port 8080`).
`linux/amd64` and `linux/arm64` builds are supported.

## Embed in an ASP.NET Core app

```bash
dotnet add package PipingServer.AspNetCore
```

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddPipingServer(options =>
{
    // options.Version = "1.0.0";              // reported by /version
    // options.WaitingTimeout = null;          // default: wait forever
});
var app = builder.Build();
app.MapPipingServer();          // mount at the root
// app.MapPipingServer("/piping"); // or under a prefix
app.Run();
```

`AddPipingServer` and `MapPipingServer` live in the conventional
`Microsoft.Extensions.DependencyInjection` and
`Microsoft.AspNetCore.Builder` namespaces, so no extra `using` is
needed with the Web SDK implicit usings. Only referencing
`PipingServerOptions` by name needs `using PipingServer.AspNetCore;`.

Notes for embedding:

- Bodies are streamed through `Request.BodyReader` to each receiver's
  `Response.BodyWriter`; nothing is buffered as a whole or written to
  storage.
- The host must allow arbitrarily large request bodies for unbounded
  streams, e.g. Kestrel `MaxRequestBodySize = null` (and consider
  `MinRequestBodyDataRate`/`MinResponseDataRate` for slow streams). The
  self-host command already does this.
- Authentication/authorization is up to the host: `MapPipingServer`
  returns the route group, so `.RequireAuthorization()` and friends can
  be applied to the whole mount.
- There is no client package; plain `HttpClient` is enough:

```csharp
using var http = new HttpClient { BaseAddress = new Uri("https://example.com") };
// Send (waits for a receiver)
await http.PutAsync("/hello", new StringContent("hello, world"));
// Get (waits for a sender)
var text = await http.GetStringAsync("/hello");
```

## Development

Requires the .NET 10 SDK. Packing a RID package additionally needs
the Native AOT toolchain for that platform (Linux: `clang` +
`zlib1g-dev`, Windows: Visual Studio C++ desktop workload, macOS:
Xcode command line tools).

```bash
dotnet build -c Release
dotnet test -c Release
# Library package (+symbols):
dotnet pack src/PipingServer.AspNetCore -c Release --output artifacts/nupkg
# Tool packages: the top-level package is a RID pointer, so pack it
# with the inner RID builds suppressed, plus one package per RID
# (Native AOT; `any` is the portable build):
dotnet pack src/dotnet-piping-server -c Release --output artifacts/nupkg \
  -p:CreateRidSpecificToolPackages=false -p:IncludeSymbols=false
dotnet pack src/dotnet-piping-server -r linux-x64 -c Release --output artifacts/nupkg
dotnet pack src/dotnet-piping-server -r any -c Release --output artifacts/nupkg \
  -p:PublishAot=false
```

Layout:

- `src/PipingServer.AspNetCore` — library (rendezvous, fan-out, endpoints)
- `src/dotnet-piping-server` — self-host command (`piping-server`)
- `test/PipingServer.AspNetCore.Tests` — specification, streaming
  (real Kestrel) and unit tests

## License

MIT. See [LICENSE.txt](LICENSE.txt).
