using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using PipingServer.AspNetCore;

namespace PipingServer.Tool
{
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            if (!CliParser.TryParse(args, out var options, out var error))
            {
                await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync(CliParser.Usage).ConfigureAwait(false);
                return 2;
            }
            if (options.Help)
            {
                await Console.Out.WriteLineAsync(CliParser.Usage).ConfigureAwait(false);
                return 0;
            }
            if (options.Version)
            {
                await Console.Out.WriteLineAsync(new PipingServerOptions().Version).ConfigureAwait(false);
                return 0;
            }

            X509Certificate2? certificate = null;
            X509Certificate2Collection? chain = null;
            if (options.EnableHttps)
            {
                try
                {
                    certificate = X509Certificate2.CreateFromPemFile(options.CrtPath!, options.KeyPath!);
                    // A fullchain PEM carries intermediates after the leaf;
                    // CreateFromPemFile loads only the leaf, so pass the
                    // rest as the chain (Node serves the whole file).
                    var all = new X509Certificate2Collection();
                    all.ImportFromPem(File.ReadAllText(options.CrtPath!));
                    chain = new X509Certificate2Collection();
                    foreach (var cert in all)
                    {
                        if (!string.Equals(cert.Thumbprint, certificate.Thumbprint,
                                StringComparison.OrdinalIgnoreCase))
                            chain.Add(cert);
                    }
                    if (chain.Count == 0)
                        chain = null;
                    if (OperatingSystem.IsWindows())
                    {
                        // Schannel cannot use ephemeral keys; round-trip
                        // through PKCS#12 with persisted key storage.
                        var pfx = certificate.Export(X509ContentType.Pfx);
                        var reloaded = X509CertificateLoader.LoadPkcs12(pfx, null,
                            X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
                        certificate.Dispose();
                        certificate = reloaded;
                    }
                }
                catch (Exception e)
                {
                    certificate?.Dispose();
                    await Console.Error.WriteLineAsync(
                        $"Failed to load the HTTPS certificate: {e.Message}").ConfigureAwait(false);
                    return 2;
                }
            }

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
            });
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
            var app = builder.Build();
            app.MapPipingServer();
            try
            {
                await app.RunAsync().ConfigureAwait(false);
            }
            finally
            {
                certificate?.Dispose();
            }
            return 0;
        }
    }
}
