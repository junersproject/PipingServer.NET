using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using PipingServer.AspNetCore;

namespace PipingServer.Tool
{
    internal static class Program
    {
        public static Task<int> Main(string[] args)
            => RunAsync(args, Console.Out, Console.Error);

        internal static async Task<int> RunAsync(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            CancellationToken cancellationToken = default,
            Action<WebApplication>? onStarted = null)
        {
            if (!CliParser.TryParse(args, out var options, out var error))
            {
                await stderr.WriteLineAsync(error).ConfigureAwait(false);
                await stderr.WriteLineAsync(CliParser.Usage).ConfigureAwait(false);
                return 2;
            }
            if (options.Help)
            {
                await stdout.WriteLineAsync(CliParser.Usage).ConfigureAwait(false);
                return 0;
            }
            if (options.Version)
            {
                await stdout.WriteLineAsync(new PipingServerOptions().Version).ConfigureAwait(false);
                return 0;
            }

            X509Certificate2? certificate = null;
            X509Certificate2Collection? chain = null;
            if (options.EnableHttps)
            {
                try
                {
                    (certificate, chain) = LoadCertificate(
                        options.CrtPath!, options.KeyPath!, OperatingSystem.IsWindows());
                }
                catch (Exception e)
                {
                    await stderr.WriteLineAsync(
                        $"Failed to load the HTTPS certificate: {e.Message}").ConfigureAwait(false);
                    return 2;
                }
            }

            var builder = CreateBuilder();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                // Bodies are streamed through without storage, so there is
                // no size limit and no minimum data rate (infinite and
                // slow streams are legitimate).
                kestrel.Limits.MaxRequestBodySize = null;
                kestrel.Limits.MinRequestBodyDataRate = null;
                kestrel.Limits.MinResponseDataRate = null;
                if (options.HostIsLocalhost)
                    kestrel.ListenLocalhost(options.HttpPort);
                else if (options.Host is { } host)
                    kestrel.Listen(host, options.HttpPort);
                else
                    kestrel.ListenAnyIP(options.HttpPort);
                if (certificate is not null)
                {
                    void ListenHttps(ListenOptions listen) => listen.UseHttps(
                        new HttpsConnectionAdapterOptions
                        {
                            ServerCertificate = certificate,
                            ServerCertificateChain = chain,
                        });
                    if (options.HostIsLocalhost)
                        kestrel.ListenLocalhost(options.HttpsPort!.Value, ListenHttps);
                    else if (options.Host is { } httpsHost)
                        kestrel.Listen(httpsHost, options.HttpsPort!.Value, ListenHttps);
                    else
                        kestrel.ListenAnyIP(options.HttpsPort!.Value, ListenHttps);
                }
            });
            builder.Services.AddPipingServer();
            WebApplication app;
            try
            {
                app = builder.Build();
                app.MapPipingServer();
                await app.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                certificate?.Dispose();
                await stderr.WriteLineAsync($"Failed to start the server: {e.Message}")
                    .ConfigureAwait(false);
                return 2;
            }
            try
            {
                onStarted?.Invoke(app);
                var stopping = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = app.Lifetime.ApplicationStopping.Register(
                    static state => ((TaskCompletionSource)state!).TrySetResult(), stopping);
                try
                {
                    await stopping.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Caller-requested shutdown (tests); stop below.
                }
                await StopAppAsync(app, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            finally
            {
                certificate?.Dispose();
            }
            return 0;
        }

        // Disable config reload watching: the default content root
        // is the cwd, and the appsettings.json reload watcher
        // recursively scans it, which delays startup by seconds when
        // the tool is launched from a huge directory. The file is
        // still read once at startup; only the watching is off.
        internal static WebApplicationBuilder CreateBuilder()
            => WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = new[] { "--hostBuilder:reloadConfigOnChange=false" },
            });

        internal static Task StopAppAsync(WebApplication app, TimeSpan timeout)
            => StopAsync(app.StopAsync, timeout);

        internal static async Task StopAsync(
            Func<CancellationToken, Task> stop, TimeSpan timeout)
        {
            using var stopTimeout = new CancellationTokenSource(timeout);
            try
            {
                await stop(stopTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown timed out; the process is exiting anyway.
            }
        }

        internal static (X509Certificate2 Certificate, X509Certificate2Collection? Chain)
            LoadCertificate(string crtPath, string keyPath, bool isWindows)
        {
            X509Certificate2? certificate = null;
            try
            {
                certificate = X509Certificate2.CreateFromPemFile(crtPath, keyPath);
                // A fullchain PEM carries intermediates after the leaf;
                // CreateFromPemFile loads only the leaf, so pass the
                // rest as the chain (Node serves the whole file).
                var all = new X509Certificate2Collection();
                all.ImportFromPem(File.ReadAllText(crtPath));
                var chain = new X509Certificate2Collection();
                foreach (var cert in all)
                {
                    if (!string.Equals(cert.Thumbprint, certificate.Thumbprint,
                            StringComparison.OrdinalIgnoreCase))
                        chain.Add(cert);
                }
                if (isWindows)
                {
                    // Schannel cannot use ephemeral keys; round-trip
                    // through PKCS#12 with persisted key storage.
                    var pfx = certificate.Export(X509ContentType.Pfx);
                    var reloaded = X509CertificateLoader.LoadPkcs12(pfx, null,
                        X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
                    certificate.Dispose();
                    certificate = reloaded;
                }
                return (certificate, chain.Count == 0 ? null : chain);
            }
            catch
            {
                certificate?.Dispose();
                throw;
            }
        }
    }
}
