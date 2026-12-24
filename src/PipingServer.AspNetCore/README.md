# PipingServer.AspNetCore

Streaming data transfer over pure HTTP/HTTPS for ASP.NET Core: a .NET
implementation of [piping-server](https://github.com/nwtgck/piping-server).
A sender `POST`/`PUT`s to a path, receivers `GET` the same path, and the
server streams the body through **without storing it** — whichever side
connects first waits for the other, and once both are connected the data
flows directly from the sender to the receivers. Infinite streams work,
and the slowest receiver applies backpressure to the sender.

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
  `MinRequestBodyDataRate`/`MinResponseDataRate` for slow streams).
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

## Self-host command

To run a standalone server instead of embedding, use the
[`dotnet-piping-server`](https://www.nuget.org/packages/dotnet-piping-server)
tool: `dnx dotnet-piping-server`.

## License

MIT.
