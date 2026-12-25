# dotnet-piping-server

Self-host command for PipingServer.NET: streaming data transfer over pure
HTTP/HTTPS, a .NET implementation of
[piping-server](https://github.com/nwtgck/piping-server). A sender
`POST`/`PUT`s to a path, receivers `GET` the same path, and the server
streams the body through **without storing it** — whichever side connects
first waits for the other, and once both are connected the data flows
directly from the sender to the receivers. Infinite streams work, and the
slowest receiver applies backpressure to the sender.

## Run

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

Then open <http://localhost:8080> or use `curl` against it:

```bash
# Send
echo 'hello, world' | curl -T - http://localhost:8080/hello
# Get
curl http://localhost:8080/hello
```

Paths can be anything (`/mypath`, `/mypath/123/`) and are case-sensitive.
Use `?n=3` on both sides for three receivers. Sender headers
`Content-Type`, `Content-Length`, `Content-Disposition` and `X-Piping`
are forwarded to receivers; `multipart/form-data` uploads transfer their
first part. Reserved paths: `/` (Web UI), `/noscript`, `/version`,
`/help`, `/favicon.ico`, `/robots.txt`. The API follows upstream
piping-server.

## Options

Options are compatible with upstream piping-server:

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

A `Dockerfile` is included in the
[repository](https://github.com/junersproject/PipingServer.NET)
(`docker build -t piping-server .` then
`docker run -p 8080:8080 piping-server`). The image contains the
Native AOT executable on the `runtime-deps` base (no .NET runtime),
runs as a non-root user, and takes the same CLI options.
`linux/amd64` and `linux/arm64` builds are supported.

## Embed in an ASP.NET Core app

To embed the server in your own app instead, use the
[`PipingServer.AspNetCore`](https://www.nuget.org/packages/PipingServer.AspNetCore)
library (`AddPipingServer` / `MapPipingServer`).

## License

MIT.
