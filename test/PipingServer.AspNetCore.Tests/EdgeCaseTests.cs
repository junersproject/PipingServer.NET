using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Assertions.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using PipingServer.AspNetCore.Internal;
using PipingServer.Tool;

namespace PipingServer.AspNetCore.Tests
{
    public class CliAndOptionsEdgeTests
    {
        [Test]
        public async Task CliBooleanInlineAndHelpVersion()
        {
            await Assert.That(CliParser.TryParse(new[] { "--help=true" }, out var help, out _)).IsTrue();
            await Assert.That(help.Help).IsTrue();
            await Assert.That(CliParser.TryParse(new[] { "--help=false" }, out var noHelp, out _)).IsTrue();
            await Assert.That(noHelp.Help).IsFalse();
            await Assert.That(CliParser.TryParse(new[] { "--version" }, out var version, out _)).IsTrue();
            await Assert.That(version.Version).IsTrue();
            await Assert.That(CliParser.TryParse(new[] { "--version=false" }, out var noVersion, out _))
                .IsTrue();
            await Assert.That(noVersion.Version).IsFalse();
            await Assert.That(CliParser.TryParse(new[] { "--help=maybe" }, out _, out var error)).IsFalse();
            await Assert.That(error ?? string.Empty).Contains("--help is a boolean");
            await Assert.That(CliParser.TryParse(new[] { "--version=maybe" }, out _, out error)).IsFalse();
            await Assert.That(error ?? string.Empty).Contains("--version is a boolean");
            await Assert.That(CliParser.TryParse(new[] { "--enable-https=maybe" }, out _, out error))
                .IsFalse();
            await Assert.That(error ?? string.Empty).Contains("--enable-https is a boolean");
        }

        [Test]
        public async Task CliHostAndMissingValues()
        {
            foreach (var host in new[] { "*", "+" })
            {
                await Assert.That(CliParser.TryParse(new[] { "--host", host }, out var options, out _))
                    .IsTrue().Because(host);
                await Assert.That(options.Host).IsNull();
                await Assert.That(options.HostIsLocalhost).IsFalse();
            }
            await Assert.That(CliParser.TryParse(new[] { "--host", "::1" }, out var v6, out _)).IsTrue();
            await Assert.That(v6.Host).IsEqualTo(IPAddress.IPv6Loopback);
            await Assert.That(CliParser.TryParse(new[] { "--http-port", "0" }, out var zero, out _)).IsTrue();
            await Assert.That(zero.HttpPort).IsEqualTo(0);
            foreach (var args in new[]
            {
                new[] { "--host" },
                new[] { "--http-port" },
                new[] { "--http-port", "-1" },
                new[] { "--https-port", "65536" },
                new[] { "--key-path" },
                new[] { "--key-path=" },
                new[] { "--crt-path" },
                new[] { "positional" },
                new[] { "--enable-https", "--https-port", "8443", "--key-path", "k.pem" },
                new[] { "--enable-https", "--https-port", "8443", "--crt-path", "c.pem" },
            })
            {
                await Assert.That(CliParser.TryParse(args, out _, out var error))
                    .IsFalse().Because(string.Join(' ', args));
                await Assert.That(string.IsNullOrEmpty(error)).IsFalse().Because(string.Join(' ', args));
            }
        }

        [Test]
        public async Task OptionsDefaultVersionParsing()
        {
            await Assert.That(PipingServerOptions.DefaultVersion(null)).IsEqualTo("1.0.0");
            await Assert.That(PipingServerOptions.DefaultVersion(string.Empty)).IsEqualTo("1.0.0");
            await Assert.That(PipingServerOptions.DefaultVersion("2.0.0")).IsEqualTo("2.0.0");
            await Assert.That(PipingServerOptions.DefaultVersion("2.0.0+abc123")).IsEqualTo("2.0.0");
            await Assert.That(PipingServerOptions.DefaultVersion(new PipingServerOptions().Version + "+meta"))
                .IsEqualTo(new PipingServerOptions().Version);
        }

        [Test]
        public async Task NormalizePatternValidation()
        {
            await Assert.That(PipingServerEndpointRouteBuilderExtensions.NormalizePattern(null))
                .IsEqualTo(string.Empty);
            await Assert.That(PipingServerEndpointRouteBuilderExtensions.NormalizePattern("/"))
                .IsEqualTo(string.Empty);
            await Assert.That(PipingServerEndpointRouteBuilderExtensions.NormalizePattern("/piping/"))
                .IsEqualTo("/piping");
            await Assert.That(() => PipingServerEndpointRouteBuilderExtensions.NormalizePattern("piping"))
                .ThrowsExactly<ArgumentException>();
            foreach (var pattern in new[] { "/{path}", "/a}", "/a*", "/a?b" })
                await Assert.That(() => PipingServerEndpointRouteBuilderExtensions.NormalizePattern(pattern))
                    .ThrowsExactly<ArgumentException>().Because(pattern);
        }

        [Test]
        public async Task HeaderRewritingAndSanitizing()
        {
            // A duplicated text/html later in the list must not slip past,
            // and a quoted comma does not split the value.
            var rewritten = PipingServerHandler.RewriteContentType(
                new StringValues(new string?[] { null, "text/plain; note=\"a,b\"", "text/html; charset=utf-8" }));
            await Assert.That(rewritten.ToString()).IsEqualTo("text/plain; charset=utf-8");
            await Assert.That(PipingServerHandler.RewriteContentType(StringValues.Empty)).IsNull();
            var plain = new StringValues("application/json");
            await Assert.That(PipingServerHandler.RewriteContentType(plain).ToString())
                .IsEqualTo(plain.ToString());
            await Assert.That(PipingServerHandler.RewriteContentType(new StringValues("TEXT/HTML")).ToString())
                .IsEqualTo("text/plain");

            await Assert.That(PipingServerHandler.SanitizePartHeader(null)).IsNull();
            await Assert.That(PipingServerHandler.SanitizePartHeader(
                    new StringValues("attachment; filename=\"a.txt\"")).ToString())
                .IsEqualTo("attachment; filename=\"a.txt\"");
            var sanitized = PipingServerHandler.SanitizePartHeader(
                new StringValues(new string?[] { "attachment; filename=\"日本語.txt\"", null }));
            await Assert.That(sanitized!.Value[0]!.All(c => c is >= ' ' and <= '~'))
                .IsTrue().Because(sanitized.Value[0] ?? string.Empty);
            await Assert.That(sanitized.Value[0]!).Contains("%E6%97%A5");
            await Assert.That(sanitized.Value[1]).IsEqualTo(string.Empty);

            await Assert.That(PipingServerHandler.SplitOutsideQuotes("\"a\\\"b,c\",d"))
                .IsEquivalentTo(new[] { "\"a\\\"b,c\"", "d" }, CollectionOrdering.Matching);
            await Assert.That(PipingServerHandler.SplitOutsideQuotes("a,b"))
                .IsEquivalentTo(new[] { "a", "b" }, CollectionOrdering.Matching);
        }
    }

    public class ProgramTests
    {
        static (string Crt, string Key, X509Certificate2 Cert) CreateCertificateFiles(string directory)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            var cert = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var crt = Path.Combine(directory, "crt.pem");
            var key = Path.Combine(directory, "key.pem");
            File.WriteAllText(crt, cert.ExportCertificatePem());
            File.WriteAllText(key, rsa.ExportPkcs8PrivateKeyPem());
            return (crt, key, cert);
        }

        // appsettings.json in the cwd is still read once at startup,
        // but it must not be watched for changes: the reload watcher
        // recursively scans the content root (the cwd) and delays
        // startup from huge directories. Changing the cwd is process
        // wide, so this test must not run in parallel.
        [Test]
        [NotInParallel]
        public async Task BuilderReadsAppSettingsWithoutReloadWatchingAsync()
        {
            var directory = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
            var original = Directory.GetCurrentDirectory();
            try
            {
                await File.WriteAllTextAsync(
                    Path.Combine(directory.FullName, "appsettings.json"),
                    "{\"PipingTestKey\":\"from-appsettings\"}");
                Directory.SetCurrentDirectory(directory.FullName);
                var builder = Program.CreateBuilder();
                try
                {
                    await Assert.That(builder.Configuration["PipingTestKey"])
                        .IsEqualTo("from-appsettings");
                    var jsonSources = builder.Configuration.Sources
                        .OfType<JsonConfigurationSource>().ToList();
                    await Assert.That(jsonSources.Count).IsGreaterThan(0);
                    var fileSources = builder.Configuration.Sources
                        .OfType<FileConfigurationSource>().ToList();
                    await Assert.That(fileSources.All(source => !source.ReloadOnChange)).IsTrue();
                }
                finally
                {
                    ((IDisposable)builder.Configuration).Dispose();
                }
            }
            finally
            {
                Directory.SetCurrentDirectory(original);
                directory.Delete(recursive: true);
            }
        }

        [Test]
        public async Task HelpVersionAndInvalidArgsAsync()
        {
            using var source = TestUtil.Timeout();
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            await Assert.That(await Program.RunAsync(new[] { "--help" }, stdout, stderr, source.Token))
                .IsEqualTo(0);
            await Assert.That(stdout.ToString()).Contains("--http-port");
            stdout = new StringWriter();
            await Assert.That(await Program.RunAsync(new[] { "--version" }, stdout, stderr, source.Token))
                .IsEqualTo(0);
            await Assert.That(stdout.ToString().Trim()).IsEqualTo(new PipingServerOptions().Version);
            await Assert.That(await Program.RunAsync(new[] { "--nope" }, stdout, stderr, source.Token))
                .IsEqualTo(2);
            await Assert.That(stderr.ToString()).Contains("Unknown option");
        }

        // Console.Out is process-global, so this test must not run in
        // parallel with any other test; capturing it is the only way to
        // cover Program.Main's Console.Out wiring.
        [Test]
        [NotInParallel]
        public async Task MainHelpAsync()
        {
            var original = Console.Out;
            var stdout = new StringWriter();
            try
            {
#pragma warning disable TUnit0055 // Deliberate Console.Out capture, see above.
                Console.SetOut(stdout);
#pragma warning restore TUnit0055
                await Assert.That(await Program.Main(new[] { "--help" })).IsEqualTo(0);
            }
            finally
            {
#pragma warning disable TUnit0055 // Restore the original Console.Out.
                Console.SetOut(original);
#pragma warning restore TUnit0055
            }
            await Assert.That(stdout.ToString()).Contains("--http-port");
        }

        [Test]
        public async Task HttpsCertificateFailureAsync()
        {
            using var source = TestUtil.Timeout();
            var stderr = new StringWriter();
            var exit = await Program.RunAsync(
                new[]
                {
                    "--enable-https", "--https-port", "0",
                    "--key-path", "/nonexistent/key.pem", "--crt-path", "/nonexistent/crt.pem",
                },
                new StringWriter(), stderr, source.Token);
            await Assert.That(exit).IsEqualTo(2);
            await Assert.That(stderr.ToString()).Contains("Failed to load the HTTPS certificate");
        }

        [Test]
        public async Task LoadCertificateWithChainAndWindowsReload()
        {
            var directory = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            try
            {
                var (crt, key, cert) = CreateCertificateFiles(directory.FullName);
                using (cert)
                {
                    var (loaded, chain) = Program.LoadCertificate(crt, key, isWindows: false);
                    using (loaded)
                    {
                        await Assert.That(loaded.Thumbprint).IsEqualTo(cert.Thumbprint);
                        await Assert.That(chain).IsNull();
                        await Assert.That(loaded.HasPrivateKey).IsTrue();
                    }
                    // Fullchain: leaf plus an intermediate copy.
                    File.AppendAllText(crt, "\n" + cert.ExportCertificatePem());
                    var (loaded2, chain2) = Program.LoadCertificate(crt, key, isWindows: false);
                    using (loaded2)
                    {
                        // The appended copy has the same thumbprint as the
                        // leaf, so it is not treated as an intermediate.
                        await Assert.That(chain2).IsNull();
                    }
                    var (reloaded, _) = Program.LoadCertificate(crt, key, isWindows: true);
                    using (reloaded)
                    {
                        await Assert.That(reloaded.Thumbprint).IsEqualTo(cert.Thumbprint);
                        await Assert.That(reloaded.HasPrivateKey).IsTrue();
                    }
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [Test]
        public async Task LoadCertificateWithDistinctIntermediateAsync()
        {
            var directory = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            try
            {
                var (crt, key, cert) = CreateCertificateFiles(directory.FullName);
                using (cert)
                {
                    using var rsa2 = RSA.Create(2048);
                    var request2 = new CertificateRequest(
                        "CN=intermediate", rsa2, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    using var intermediate = request2.CreateSelfSigned(
                        DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                    File.AppendAllText(crt, "\n" + intermediate.ExportCertificatePem());
                    var (loaded, chain) = Program.LoadCertificate(crt, key, isWindows: false);
                    using (loaded)
                    {
                        await Assert.That(chain).IsNotNull();
                        await Assert.That(chain!.Count).IsEqualTo(1);
                        await Assert.That(chain[0].Thumbprint).IsEqualTo(intermediate.Thumbprint);
                    }
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
            await Task.CompletedTask;
        }

        static int FreePort()
        {
            using var listener = new System.Net.Sockets.TcpListener(
                System.Net.IPAddress.Loopback, 0);
            listener.Start();
            return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        async Task<IReadOnlyCollection<string>> StartAndStopAsync(string[] args)
        {
            using var source = TestUtil.Timeout(30);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var started = new TaskCompletionSource<Microsoft.AspNetCore.Builder.WebApplication>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var run = Program.RunAsync(
                args, new StringWriter(), new StringWriter(), stop.Token,
                app => started.TrySetResult(app));
            var app = await started.Task.WaitAsync(source.Token);
            var urls = app.Urls.ToArray();
            app.Lifetime.StopApplication();
            await Assert.That(await run.WaitAsync(source.Token)).IsEqualTo(0);
            return urls;
        }

        // FreePort() releases the port before the server binds it, so
        // another test binding an ephemeral port could claim it in
        // between; run without any parallel tests.
        [Test]
        [NotInParallel]
        public async Task StartsWithHostVariantsAsync()
        {
            var any = await StartAndStopAsync(new[] { "--http-port", "0" });
            await Assert.That(any.Any(u => u.StartsWith("http://", StringComparison.Ordinal)))
                .IsTrue().Because(string.Join(',', any));
            // Kestrel does not support dynamic ports with ListenLocalhost.
            var localhost = await StartAndStopAsync(
                new[] { "--host", "localhost", "--http-port", FreePort().ToString() });
            await Assert.That(localhost.Count >= 1).IsTrue();
            var loopback = await StartAndStopAsync(
                new[] { "--host", "127.0.0.1", "--http-port", "0" });
            await Assert.That(loopback.Any(u => u.Contains("127.0.0.1")))
                .IsTrue().Because(string.Join(',', loopback));
        }

        [Test]
        public async Task StartFailureReturnsErrorAsync()
        {
            using var source = TestUtil.Timeout();
            var stderr = new StringWriter();
            // Dynamic port binding with localhost is rejected by Kestrel.
            var exit = await Program.RunAsync(
                new[] { "--host", "localhost", "--http-port", "0" },
                new StringWriter(), stderr, source.Token);
            await Assert.That(exit).IsEqualTo(2);
            await Assert.That(stderr.ToString()).Contains("Failed to start the server");
        }

        [Test]
        public async Task StopAppTimeoutIsSwallowedAsync()
        {
            using var source = TestUtil.Timeout();
            Microsoft.AspNetCore.Builder.WebApplication? captured = null;
            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var run = Program.RunAsync(
                new[] { "--host", "127.0.0.1", "--http-port", "0" },
                new StringWriter(), new StringWriter(), source.Token,
                app => { captured = app; started.TrySetResult(); });
            await started.Task.WaitAsync(source.Token);
            // Zero shutdown timeout on a running app must not throw.
            await Program.StopAppAsync(captured!, TimeSpan.Zero);
            await Program.StopAsync(
                _ => throw new OperationCanceledException(), TimeSpan.FromSeconds(1));
            captured!.Lifetime.StopApplication();
            await Assert.That(await run.WaitAsync(source.Token)).IsEqualTo(0);
        }

        [Test]
        public async Task CallerCancellationStopsServerAsync()
        {
            using var source = TestUtil.Timeout();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var run = Program.RunAsync(
                new[] { "--host", "127.0.0.1", "--http-port", "0" },
                new StringWriter(), new StringWriter(), stop.Token,
                _ => started.TrySetResult());
            await started.Task.WaitAsync(source.Token);
            stop.Cancel();
            await Assert.That(await run.WaitAsync(source.Token)).IsEqualTo(0);
        }

        // FreePort() releases the port before the server binds it, so
        // another test binding an ephemeral port could claim it in
        // between; run without any parallel tests.
        [Test]
        [NotInParallel]
        public async Task StartsWithHttpsVariantsAsync()
        {
            var directory = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            try
            {
                var (crt, key, cert) = CreateCertificateFiles(directory.FullName);
                cert.Dispose();
                string[] HttpsArgs(params string[] extra) => new[]
                {
                    "--http-port", "0", "--enable-https", "--https-port", "0",
                    "--key-path", key, "--crt-path", crt,
                }.Concat(extra).ToArray();
                var any = await StartAndStopAsync(HttpsArgs());
                await Assert.That(any.Any(u => u.StartsWith("https://", StringComparison.Ordinal)))
                    .IsTrue().Because(string.Join(',', any));
                var localhost = await StartAndStopAsync(HttpsArgs(
                    "--host", "localhost", "--http-port", FreePort().ToString(),
                    "--https-port", FreePort().ToString()));
                await Assert.That(localhost.Any(u => u.StartsWith("https://", StringComparison.Ordinal)))
                    .IsTrue();
                var loopback = await StartAndStopAsync(HttpsArgs("--host", "127.0.0.1"));
                await Assert.That(loopback.Any(u => u.StartsWith("https://127.0.0.1", StringComparison.Ordinal)))
                    .IsTrue().Because(string.Join(',', loopback));
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        // A fullchain PEM as a real deployment would have it: a leaf
        // for 127.0.0.1/localhost signed by an intermediate, written
        // leaf first, then the intermediate. The root that signed
        // the intermediate is not written to the file. (The
        // intermediate must not be self-signed: TLS stacks omit
        // self-signed roots from the presented chain.)
        static (string Crt, string Key, X509Certificate2 Leaf, X509Certificate2 Intermediate)
            CreateFullchainFiles(string directory)
        {
            X509Certificate2? root = null;
            X509Certificate2? intermediate = null;
            X509Certificate2? leaf = null;
            try
            {
                using var rootRsa = RSA.Create(2048);
                var rootRequest = new CertificateRequest(
                    "CN=root", rootRsa,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                rootRequest.CertificateExtensions.Add(
                    new X509BasicConstraintsExtension(true, true, 1, true));
                rootRequest.CertificateExtensions.Add(
                    new X509KeyUsageExtension(
                        X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                        true));
                rootRequest.CertificateExtensions.Add(
                    new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
                root = rootRequest.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

                using var intermediateRsa = RSA.Create(2048);
                var intermediateRequest = new CertificateRequest(
                    "CN=intermediate", intermediateRsa,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                intermediateRequest.CertificateExtensions.Add(
                    new X509BasicConstraintsExtension(true, true, 0, true));
                intermediateRequest.CertificateExtensions.Add(
                    new X509KeyUsageExtension(
                        X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                        true));
                intermediateRequest.CertificateExtensions.Add(
                    new X509SubjectKeyIdentifierExtension(
                        intermediateRequest.PublicKey, false));
                using var intermediateWithoutKey = intermediateRequest.Create(
                    root,
                    DateTimeOffset.UtcNow.AddHours(-12), DateTimeOffset.UtcNow.AddHours(12),
                    Guid.NewGuid().ToByteArray());
                intermediate = intermediateWithoutKey.CopyWithPrivateKey(intermediateRsa);

                using var leafRsa = RSA.Create(2048);
                var leafRequest = new CertificateRequest(
                    "CN=localhost", leafRsa,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                leafRequest.CertificateExtensions.Add(
                    new X509BasicConstraintsExtension(false, false, 0, false));
                leafRequest.CertificateExtensions.Add(
                    new X509KeyUsageExtension(
                        X509KeyUsageFlags.DigitalSignature |
                        X509KeyUsageFlags.KeyEncipherment, true));
                leafRequest.CertificateExtensions.Add(
                    new X509EnhancedKeyUsageExtension(
                        new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                var san = new SubjectAlternativeNameBuilder();
                san.AddIpAddress(IPAddress.Loopback);
                san.AddDnsName("localhost");
                leafRequest.CertificateExtensions.Add(san.Build());
                leaf = leafRequest.Create(
                    intermediate,
                    DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(12),
                    Guid.NewGuid().ToByteArray());

                var crt = Path.Combine(directory, "fullchain.pem");
                var key = Path.Combine(directory, "key.pem");
                File.WriteAllText(
                    crt, leaf.ExportCertificatePem() + "\n" +
                    intermediate.ExportCertificatePem());
                File.WriteAllText(key, leafRsa.ExportPkcs8PrivateKeyPem());
                return (crt, key, leaf, intermediate);
            }
            catch
            {
                leaf?.Dispose();
                intermediate?.Dispose();
                throw;
            }
            finally
            {
                root?.Dispose();
            }
        }

        // On Windows, SslStreamCertificateContext inserts the
        // server's intermediate into CurrentUser\CA so Schannel can
        // find it, and never removes it; clean it up after the test.
        static void RemoveIntermediateFromWindowsStore(X509Certificate2 intermediate)
        {
            if (!OperatingSystem.IsWindows())
                return;
            try
            {
                using var store = new X509Store(
                    StoreName.CertificateAuthority, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                foreach (var cert in store.Certificates.Find(
                             X509FindType.FindByThumbprint, intermediate.Thumbprint, false))
                {
                    store.Remove(cert);
                    cert.Dispose();
                }
            }
            catch (CryptographicException)
            {
                // Best effort only: removal can be denied (observed on
                // the Windows CI runner), and a leftover intermediate
                // in the store must not fail the handshake test.
            }
        }

        // The listener-start tests above never complete a TLS
        // handshake, so on Windows the Schannel path (persisted key
        // storage plus the presented chain) went unexercised. This
        // test performs a real handshake against a fullchain
        // certificate on every OS: Schannel on Windows, OpenSSL /
        // SecureTransport elsewhere. Dynamic ports only, so it can
        // run in parallel.
        [Test]
        public async Task HttpsHandshakeServesVersionWithFullchainAsync()
        {
            var directory = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            try
            {
                var (crt, key, leaf, intermediate) =
                    CreateFullchainFiles(directory.FullName);
                using (leaf)
                using (intermediate)
                {
                    using var source = TestUtil.Timeout(30);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                        source.Token);
                    var stderr = new StringWriter();
                    var started = new TaskCompletionSource<WebApplication>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    var run = Program.RunAsync(
                        new[]
                        {
                            "--host", "127.0.0.1", "--http-port", "0",
                            "--enable-https", "--https-port", "0",
                            "--key-path", key, "--crt-path", crt,
                        },
                        new StringWriter(), stderr, stop.Token,
                        app => started.TrySetResult(app));
                    WebApplication? app = null;
                    int? exit = null;
                    try
                    {
                        // Race startup against the run task so a startup
                        // failure surfaces immediately with its stderr
                        // instead of hanging until the timeout.
                        var completed = await Task.WhenAny(started.Task, run)
                            .WaitAsync(source.Token);
                        if (completed == run)
                        {
                            throw new InvalidOperationException(
                                $"Server exited during startup with {await run}: " +
                                stderr);
                        }
                        app = await started.Task;
                        var httpsUrl = app.Urls.First(u => u.StartsWith(
                            "https://127.0.0.1", StringComparison.Ordinal));
                        string[] presented = Array.Empty<string>();
                        using var handler = new HttpClientHandler
                        {
                            UseProxy = false,
                            ServerCertificateCustomValidationCallback =
                                (_, _, chain, _) =>
                                {
                                    Volatile.Write(ref presented,
                                        chain?.ChainElements
                                            .Select(e => e.Certificate.Thumbprint)
                                            .ToArray() ?? Array.Empty<string>());
                                    return true;
                                },
                        };
                        using var client = new HttpClient(handler)
                        {
                            Timeout = Timeout.InfiniteTimeSpan,
                        };
                        using var response = await client.GetAsync(
                            httpsUrl + "/version", source.Token);
                        await Assert.That(response.StatusCode)
                            .IsEqualTo(HttpStatusCode.OK);
                        var body = await response.Content
                            .ReadAsStringAsync(source.Token);
                        await Assert.That(body)
                            .IsEqualTo(new PipingServerOptions().Version + "\n");
                        // The server must present the intermediate as
                        // well as the leaf, not the leaf alone.
                        // ChainElements is the client-built chain, whose
                        // exact length can vary by platform, so assert
                        // membership rather than an exact chain. (On
                        // Windows the intermediate may also be found in
                        // CurrentUser\CA, where the server context put
                        // it; the handshake itself is the main check
                        // there.)
                        var chainThumbprints = Volatile.Read(ref presented);
                        await Assert.That(chainThumbprints.Length >= 2).IsTrue()
                            .Because(string.Join(',', chainThumbprints));
                        await Assert.That(chainThumbprints[0])
                            .IsEqualTo(leaf.Thumbprint);
                        await Assert.That(chainThumbprints)
                            .Contains(intermediate.Thumbprint);
                    }
                    finally
                    {
                        stop.Cancel();
                        app?.Lifetime.StopApplication();
                        try
                        {
                            using var shutdown = new CancellationTokenSource(
                                TimeSpan.FromSeconds(10));
                            exit = await run.WaitAsync(shutdown.Token);
                        }
                        catch
                        {
                            // Shutdown trouble must not mask the test
                            // outcome; exit stays null and is asserted
                            // below only on the normal path.
                        }
                        RemoveIntermediateFromWindowsStore(intermediate);
                    }
                    await Assert.That(exit).IsEqualTo(0);
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }
}
