using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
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
            if (options.EnableHttps)
            {
                try
                {
                    certificate = X509Certificate2.CreateFromPemFile(options.CrtPath!, options.KeyPath!);
                }
                catch (Exception e)
                {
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
                if (options.Host is { } host)
                    kestrel.Listen(host, options.HttpPort);
                else
                    kestrel.ListenAnyIP(options.HttpPort);
                if (certificate is not null)
                {
                    void ListenHttps(ListenOptions listen) => listen.UseHttps(certificate);
                    if (options.Host is { } httpsHost)
                        kestrel.Listen(httpsHost, options.HttpsPort!.Value, ListenHttps);
                    else
                        kestrel.ListenAnyIP(options.HttpsPort!.Value, ListenHttps);
                }
            });
            builder.Services.AddPipingServer();
            var app = builder.Build();
            app.MapPipingServer();
            await app.RunAsync().ConfigureAwait(false);
            return 0;
        }
    }
}
