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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PipingServer.AspNetCore.Internal;
using PipingServer.Tool;

namespace PipingServer.AspNetCore.Tests
{
    [TestClass]
    public class CliAndOptionsEdgeTests
    {
        [TestMethod]
        public void CliBooleanInlineAndHelpVersion()
        {
            Assert.IsTrue(CliParser.TryParse(new[] { "--help=true" }, out var help, out _));
            Assert.IsTrue(help.Help);
            Assert.IsTrue(CliParser.TryParse(new[] { "--help=false" }, out var noHelp, out _));
            Assert.IsFalse(noHelp.Help);
            Assert.IsTrue(CliParser.TryParse(new[] { "--version" }, out var version, out _));
            Assert.IsTrue(version.Version);
            Assert.IsTrue(CliParser.TryParse(new[] { "--version=false" }, out var noVersion, out _));
            Assert.IsFalse(noVersion.Version);
            Assert.IsFalse(CliParser.TryParse(new[] { "--help=maybe" }, out _, out var error));
            StringAssert.Contains(error ?? string.Empty, "--help is a boolean");
            Assert.IsFalse(CliParser.TryParse(new[] { "--version=maybe" }, out _, out error));
            StringAssert.Contains(error ?? string.Empty, "--version is a boolean");
            Assert.IsFalse(CliParser.TryParse(new[] { "--enable-https=maybe" }, out _, out error));
            StringAssert.Contains(error ?? string.Empty, "--enable-https is a boolean");
        }

        [TestMethod]
        public void CliHostAndMissingValues()
        {
            foreach (var host in new[] { "*", "+" })
            {
                Assert.IsTrue(CliParser.TryParse(new[] { "--host", host }, out var options, out _), host);
                Assert.IsNull(options.Host);
                Assert.IsFalse(options.HostIsLocalhost);
            }
            Assert.IsTrue(CliParser.TryParse(new[] { "--host", "::1" }, out var v6, out _));
            Assert.AreEqual(IPAddress.IPv6Loopback, v6.Host);
            Assert.IsTrue(CliParser.TryParse(new[] { "--http-port", "0" }, out var zero, out _));
            Assert.AreEqual(0, zero.HttpPort);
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
                Assert.IsFalse(CliParser.TryParse(args, out _, out var error), string.Join(' ', args));
                Assert.IsFalse(string.IsNullOrEmpty(error), string.Join(' ', args));
            }
        }

        [TestMethod]
        public void OptionsDefaultVersionParsing()
        {
            Assert.AreEqual("1.0.0-alpha.4", PipingServerOptions.DefaultVersion(null));
            Assert.AreEqual("1.0.0-alpha.4", PipingServerOptions.DefaultVersion(string.Empty));
            Assert.AreEqual("2.0.0", PipingServerOptions.DefaultVersion("2.0.0"));
            Assert.AreEqual("2.0.0", PipingServerOptions.DefaultVersion("2.0.0+abc123"));
            Assert.AreEqual(new PipingServerOptions().Version,
                PipingServerOptions.DefaultVersion(new PipingServerOptions().Version + "+meta"));
        }

        [TestMethod]
        public void NormalizePatternValidation()
        {
            Assert.AreEqual(string.Empty, PipingServerEndpointRouteBuilderExtensions.NormalizePattern(null));
            Assert.AreEqual(string.Empty, PipingServerEndpointRouteBuilderExtensions.NormalizePattern("/"));
            Assert.AreEqual("/piping", PipingServerEndpointRouteBuilderExtensions.NormalizePattern("/piping/"));
            Assert.ThrowsExactly<ArgumentException>(
                () => PipingServerEndpointRouteBuilderExtensions.NormalizePattern("piping"));
            foreach (var pattern in new[] { "/{path}", "/a}", "/a*", "/a?b" })
                Assert.ThrowsExactly<ArgumentException>(
                    () => PipingServerEndpointRouteBuilderExtensions.NormalizePattern(pattern), pattern);
        }

        [TestMethod]
        public void HeaderRewritingAndSanitizing()
        {
            // A duplicated text/html later in the list must not slip past,
            // and a quoted comma does not split the value.
            var rewritten = PipingServerHandler.RewriteContentType(
                new StringValues(new string?[] { null, "text/plain; note=\"a,b\"", "text/html; charset=utf-8" }));
            Assert.AreEqual("text/plain; charset=utf-8", rewritten.ToString());
            Assert.IsNull(PipingServerHandler.RewriteContentType(StringValues.Empty));
            var plain = new StringValues("application/json");
            Assert.AreEqual(plain.ToString(),
                PipingServerHandler.RewriteContentType(plain).ToString());
            Assert.AreEqual("text/plain",
                PipingServerHandler.RewriteContentType(new StringValues("TEXT/HTML")).ToString());

            Assert.IsNull(PipingServerHandler.SanitizePartHeader(null));
            Assert.AreEqual("attachment; filename=\"a.txt\"",
                PipingServerHandler.SanitizePartHeader(
                    new StringValues("attachment; filename=\"a.txt\"")).ToString());
            var sanitized = PipingServerHandler.SanitizePartHeader(
                new StringValues(new string?[] { "attachment; filename=\"日本語.txt\"", null }));
            Assert.IsTrue(sanitized!.Value[0]!.All(c => c is >= ' ' and <= '~'), sanitized.Value[0]);
            StringAssert.Contains(sanitized.Value[0]!, "%E6%97%A5");
            Assert.AreEqual(string.Empty, sanitized.Value[1]);

            CollectionAssert.AreEqual(
                new[] { "\"a\\\"b,c\"", "d" },
                PipingServerHandler.SplitOutsideQuotes("\"a\\\"b,c\",d"));
            CollectionAssert.AreEqual(
                new[] { "a", "b" }, PipingServerHandler.SplitOutsideQuotes("a,b"));
        }
    }

    [TestClass]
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

        [TestMethod]
        public async Task HelpVersionAndInvalidArgsAsync()
        {
            using var source = TestUtil.Timeout();
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            Assert.AreEqual(0, await Program.RunAsync(new[] { "--help" }, stdout, stderr, source.Token));
            StringAssert.Contains(stdout.ToString(), "--http-port");
            stdout = new StringWriter();
            Assert.AreEqual(0, await Program.RunAsync(new[] { "--version" }, stdout, stderr, source.Token));
            Assert.AreEqual(new PipingServerOptions().Version, stdout.ToString().Trim());
            Assert.AreEqual(2, await Program.RunAsync(new[] { "--nope" }, stdout, stderr, source.Token));
            StringAssert.Contains(stderr.ToString(), "Unknown option");
        }

        [TestMethod]
        public async Task MainHelpAsync()
        {
            var original = Console.Out;
            var stdout = new StringWriter();
            try
            {
                Console.SetOut(stdout);
                Assert.AreEqual(0, await Program.Main(new[] { "--help" }));
            }
            finally
            {
                Console.SetOut(original);
            }
            StringAssert.Contains(stdout.ToString(), "--http-port");
        }

        [TestMethod]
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
            Assert.AreEqual(2, exit);
            StringAssert.Contains(stderr.ToString(), "Failed to load the HTTPS certificate");
        }

        [TestMethod]
        public void LoadCertificateWithChainAndWindowsReload()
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
                        Assert.AreEqual(cert.Thumbprint, loaded.Thumbprint);
                        Assert.IsNull(chain);
                        Assert.IsTrue(loaded.HasPrivateKey);
                    }
                    // Fullchain: leaf plus an intermediate copy.
                    File.AppendAllText(crt, "\n" + cert.ExportCertificatePem());
                    var (loaded2, chain2) = Program.LoadCertificate(crt, key, isWindows: false);
                    using (loaded2)
                    {
                        // The appended copy has the same thumbprint as the
                        // leaf, so it is not treated as an intermediate.
                        Assert.IsNull(chain2);
                    }
                    var (reloaded, _) = Program.LoadCertificate(crt, key, isWindows: true);
                    using (reloaded)
                    {
                        Assert.AreEqual(cert.Thumbprint, reloaded.Thumbprint);
                        Assert.IsTrue(reloaded.HasPrivateKey);
                    }
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [TestMethod]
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
                        Assert.IsNotNull(chain);
                        Assert.AreEqual(1, chain!.Count);
                        Assert.AreEqual(intermediate.Thumbprint, chain[0].Thumbprint);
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
            Assert.AreEqual(0, await run.WaitAsync(source.Token));
            return urls;
        }

        [TestMethod]
        public async Task StartsWithHostVariantsAsync()
        {
            var any = await StartAndStopAsync(new[] { "--http-port", "0" });
            Assert.IsTrue(any.Any(u => u.StartsWith("http://", StringComparison.Ordinal)), string.Join(',', any));
            // Kestrel does not support dynamic ports with ListenLocalhost.
            var localhost = await StartAndStopAsync(
                new[] { "--host", "localhost", "--http-port", FreePort().ToString() });
            Assert.IsTrue(localhost.Count >= 1);
            var loopback = await StartAndStopAsync(
                new[] { "--host", "127.0.0.1", "--http-port", "0" });
            Assert.IsTrue(loopback.Any(u => u.Contains("127.0.0.1")), string.Join(',', loopback));
        }

        [TestMethod]
        public async Task StartFailureReturnsErrorAsync()
        {
            using var source = TestUtil.Timeout();
            var stderr = new StringWriter();
            // Dynamic port binding with localhost is rejected by Kestrel.
            var exit = await Program.RunAsync(
                new[] { "--host", "localhost", "--http-port", "0" },
                new StringWriter(), stderr, source.Token);
            Assert.AreEqual(2, exit);
            StringAssert.Contains(stderr.ToString(), "Failed to start the server");
        }

        [TestMethod]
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
            Assert.AreEqual(0, await run.WaitAsync(source.Token));
        }

        [TestMethod]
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
            Assert.AreEqual(0, await run.WaitAsync(source.Token));
        }

        [TestMethod]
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
                Assert.IsTrue(any.Any(u => u.StartsWith("https://", StringComparison.Ordinal)),
                    string.Join(',', any));
                var localhost = await StartAndStopAsync(HttpsArgs(
                    "--host", "localhost", "--http-port", FreePort().ToString(),
                    "--https-port", FreePort().ToString()));
                Assert.IsTrue(localhost.Any(u => u.StartsWith("https://", StringComparison.Ordinal)));
                var loopback = await StartAndStopAsync(HttpsArgs("--host", "127.0.0.1"));
                Assert.IsTrue(loopback.Any(u => u.StartsWith("https://127.0.0.1", StringComparison.Ordinal)),
                    string.Join(',', loopback));
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }
}
