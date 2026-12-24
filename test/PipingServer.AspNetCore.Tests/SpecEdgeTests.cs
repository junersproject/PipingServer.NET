using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Assertions.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace PipingServer.AspNetCore.Tests
{
    public class SpecEdgeTests
    {
        [Test]
        public async Task MultipartOnlyFirstPartTransferredAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var multipart = new MultipartFormDataContent
            {
                { new StringContent("first", Encoding.UTF8, "text/plain"), "input_file", "a.txt" },
                { new StringContent("second", Encoding.UTF8, "text/plain"), "other", "b.txt" },
            };
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/multipart-first", multipart, source.Token);
            using (receiverResponse)
                await Assert.That(receiver).IsEqualTo("first");
        }

        [Test]
        public async Task WaitingTimeoutDoesNotCutEstablishedStreamAsync()
        {
            await using var app = await TestApp.CreateAsync(
                configure: options => options.WaitingTimeout = TimeSpan.FromMilliseconds(300));
            using var source = TestUtil.Timeout();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/slow-established");
                request.Content = new GatedContent("first-", "second", gate.Task);
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            var receiver = Task.Run(async () =>
            {
                using var response = await app.Client.GetAsync(
                    "/slow-established", HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            // Well past the waiting timeout, but the transfer is established.
            await Task.Delay(900, source.Token);
            gate.SetResult();
            await Assert.That(await receiver).IsEqualTo("first-second");
            await Assert.That(await sender).Contains("[INFO] Sent successfully!\n");
        }

        [Test]
        public async Task PathReusableAfterTransferAndBinaryIntegrityAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var payload = new byte[256 * 1024];
            RandomNumberGenerator.Fill(payload);
            for (var i = 0; i < 2; i++)
            {
                var sender = Task.Run(async () =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Put, "/binary");
                    request.Content = new ByteArrayContent(payload);
                    using var response = await app.Client.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                    return await TestUtil.ReadStringAsync(response, source.Token);
                }, source.Token);
                using var receiverResponse = await app.Client.GetAsync(
                    "/binary", HttpCompletionOption.ResponseHeadersRead, source.Token);
                var received = await receiverResponse.Content.ReadAsByteArrayAsync(source.Token);
                await Assert.That(received).IsEquivalentTo(payload, CollectionOrdering.Matching);
                await Assert.That(await sender).Contains("[INFO] Sent successfully!\n");
            }
        }

        [Test]
        public async Task ReservedPathsAreCaseSensitiveAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            // /VERSION is a pipe path, not the reserved /version.
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/VERSION",
                new StringContent("pipe", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                await Assert.That(receiver).IsEqualTo("pipe");
        }

        [Test]
        public async Task PercentEncodedPathMatchesDecodedAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/a%20b");
                request.Content = new StringContent("space", Encoding.UTF8, "text/plain");
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            await Task.Delay(200, source.Token);
            using var receiverResponse = await app.Client.GetAsync(
                "/a b", HttpCompletionOption.ResponseHeadersRead, source.Token);
            await Assert.That(await TestUtil.ReadStringAsync(receiverResponse, source.Token))
                .IsEqualTo("space");
            await sender;
        }

        [Test]
        public async Task NQueryVariantsAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            foreach (var query in new[] { "?n=1.5", "?n=", "?n=99999999999999999999" })
            {
                using var response = await app.Client.GetAsync("/x" + query, source.Token);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest).Because(query);
            }
            // n=+1 is accepted (leading sign), as upstream parseInt does.
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/plus?n=%2B1",
                new StringContent("plus", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                await Assert.That(receiver).IsEqualTo("plus");
        }

        [Test]
        public async Task OptionsWithoutPrivateNetworkRequestAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Options, "/x");
            using var response = await app.Client.SendAsync(request, source.Token);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Headers.Contains("Access-Control-Allow-Private-Network")).IsFalse();
            await Assert.That(response.Headers.GetValues("Vary").Single())
                .IsEqualTo("Access-Control-Request-Private-Network");
            using var request2 = new HttpRequestMessage(HttpMethod.Options, "/x");
            request2.Headers.Add("Access-Control-Request-Private-Network", "false");
            using var response2 = await app.Client.SendAsync(request2, source.Token);
            await Assert.That(response2.Headers.Contains("Access-Control-Allow-Private-Network")).IsFalse();
        }

        [Test]
        public async Task NoscriptFileModeAndEmptyPathAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync("/noscript", source.Token);
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            await Assert.That(body).Contains("name=\"input_file\" disabled");
            await Assert.That(body).Contains("value=\"file\" checked");
            await Assert.That(body.Contains("action=\"/", StringComparison.Ordinal)).IsFalse();
            using var response2 = await app.Client.GetAsync(
                "/noscript?path=abc&mode=file", source.Token);
            var body2 = await TestUtil.ReadStringAsync(response2, source.Token);
            await Assert.That(body2).Contains("action=\"/abc\"");
            await Assert.That(body2).Contains("name=\"input_file\">");
        }

        [Test]
        public async Task CustomVersionAndMountSlashAsync()
        {
            await using var app = await TestApp.CreateAsync(
                pattern: "/",
                configure: options => options.Version = "9.9.9-test");
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync("/version", source.Token);
            await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                .IsEqualTo("9.9.9-test\n");
            using var help = await app.Client.GetAsync("/help", source.Token);
            await Assert.That(await TestUtil.ReadStringAsync(help, source.Token))
                .StartsWith("Help for Piping Server 9.9.9-test\n");
        }

        [Test]
        public async Task NullArgumentsRejected()
        {
            await Assert.That(() => PipingServerServiceCollectionExtensions.AddPipingServer(null!))
                .ThrowsExactly<ArgumentNullException>();
            await Assert.That(() => PipingServerEndpointRouteBuilderExtensions.MapPipingServer(null!))
                .ThrowsExactly<ArgumentNullException>();
        }

        [Test]
        public async Task ServiceWorkerOtherValueAllowedAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/sw-ok");
                request.Content = new StringContent("ok", Encoding.UTF8, "text/plain");
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/sw-ok");
            request.Headers.Add("Service-Worker", "navigation-preload");
            using var receiverResponse = await app.Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, source.Token);
            await Assert.That(await TestUtil.ReadStringAsync(receiverResponse, source.Token)).IsEqualTo("ok");
            await sender;
        }

        [Test]
        public async Task HelpForwardedProtoAndHostAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/help");
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Host = "example.com:8443";
            using var response = await app.Client.SendAsync(request, source.Token);
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            await Assert.That(body).Contains("curl https://example.com:8443/mypath");
        }
    }
}
