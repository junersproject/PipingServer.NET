using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PipingServer.AspNetCore;

namespace PipingServer.AspNetCore.Tests
{
    /// <summary>Hosts the piping endpoints on TestServer or real Kestrel.</summary>
    internal sealed class TestApp : IAsyncDisposable
    {
        readonly WebApplication app;

        TestApp(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }
        public Uri? BaseAddress => Client.BaseAddress;

        public static async Task<TestApp> CreateAsync(
            string? pattern = null,
            Action<PipingServerOptions>? configure = null,
            bool useKestrel = false,
            string? secondPattern = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
            });
            builder.Logging.ClearProviders();
            if (useKestrel)
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.WebHost.ConfigureKestrel(kestrel =>
                {
                    kestrel.Limits.MaxRequestBodySize = null;
                    kestrel.Limits.MinRequestBodyDataRate = null;
                    kestrel.Limits.MinResponseDataRate = null;
                });
            }
            else
            {
                builder.WebHost.UseTestServer();
            }
            builder.Services.AddPipingServer(configure);
            var app = builder.Build();
            app.MapPipingServer(pattern);
            if (secondPattern is not null)
                app.MapPipingServer(secondPattern);
            await app.StartAsync();
            HttpClient client;
            if (useKestrel)
            {
                client = new HttpClient(new HttpClientHandler { UseProxy = false })
                {
                    BaseAddress = new Uri(app.Urls.First()),
                };
            }
            else
            {
                client = app.GetTestServer().CreateClient();
            }
            return new TestApp(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    internal static class TestUtil
    {
        public static CancellationTokenSource Timeout(int seconds = 15)
            => new(TimeSpan.FromSeconds(seconds));

        public static async Task<string> ReadStringAsync(HttpResponseMessage response, CancellationToken token)
            => await response.Content.ReadAsStringAsync(token);

        /// <summary>Runs a sender and one receiver concurrently; returns both bodies.</summary>
        public static async Task<(string Sender, HttpResponseMessage ReceiverResponse, string Receiver)> TransferAsync(
            HttpClient client,
            string path,
            HttpContent content,
            CancellationToken token,
            Action<HttpRequestMessage>? configureSender = null,
            HttpMethod? senderMethod = null)
        {
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(senderMethod ?? HttpMethod.Put, path);
                request.Content = content;
                configureSender?.Invoke(request);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
            }, token);
            var receiver = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                var body = await response.Content.ReadAsStringAsync(token);
                return (response, body);
            }, token);
            var (senderStatus, senderBody) = await sender;
            var (receiverResponse, receiverBody) = await receiver;
            if (senderStatus != HttpStatusCode.OK)
                throw new InvalidOperationException($"Sender status {senderStatus}: {senderBody}");
            return (senderBody, receiverResponse, receiverBody);
        }
    }

    /// <summary>Upload content that writes a first chunk, waits, then the rest.</summary>
    internal sealed class GatedContent : HttpContent
    {
        readonly string first;
        readonly string rest;
        readonly Task gate;

        public GatedContent(string first, string rest, Task gate)
        {
            this.first = first;
            this.rest = rest;
            this.gate = gate;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => await SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(first), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await gate.WaitAsync(cancellationToken);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(rest), cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
