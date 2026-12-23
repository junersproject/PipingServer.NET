# PipingServer.NET

A .NET port of [piping-server](https://github.com/nwtgck/piping-server):
streaming data transfer over pure HTTP/HTTPS. A sender `POST`/`PUT`s to a
path, receivers `GET` the same path, and the server streams the body
through without storing it. Whichever side connects first waits for the
other.

This project started in 2019 as a way to study WCF by porting
piping-server (see the
[Qiita article](https://qiita.com/juner/items/35732712109a5cd27736)),
moved to ASP.NET Core, and was then set aside. The API reference is
upstream piping-server.

## Status

This branch is a modernization baseline: the 2020 codebase brought back
to a buildable, testable state on .NET 10 before a planned rebuild as a
self-host command plus its library. The current package split
(`PipingServer.Mvc.*` etc.) is not necessarily the final shape.

## Build and test

Requires the .NET 10 SDK.

```bash
dotnet build -c Release
dotnet test -c Release --filter "TestCategory!=External"
```

Tests in the `External` category talk to live external piping servers
and are excluded from the default run.

## Run the sample app

```bash
dotnet run --project app/PipingServer.App
```

Then, for example:

```bash
# Send
echo 'hello, world' | curl -T - http://localhost:5000/hello
# Get
curl http://localhost:5000/hello
```

## Layout

- `src/PipingServer.Core.Abstract`, `src/PipingServer.Core` — pipe core
- `src/PipingServer.Mvc*` — ASP.NET Core MVC integration (controllers,
  binding, stream converters including multipart/form-data)
- `src/PipingServer.Client` — HTTP client for a piping server
- `app/PipingServer.App` — sample self-host app
- `test/` — MSTest projects

## License

MIT. See [LICENSE.txt](LICENSE.txt).
