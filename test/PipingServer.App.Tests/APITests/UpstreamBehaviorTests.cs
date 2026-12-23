using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PipingServer.Client;

namespace PipingServer.App.APITests
{
    /// <summary>
    /// Behavior aligned with upstream nwtgck/piping-server.
    /// </summary>
    public partial class ServiceAPITests
    {
        [TestMethod, TestCategory("Example")]
        public async Task HeaderForwardingAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            var message = "Hello World.";
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/header-forwarding-test");
                request.Content = new StringContent(message, Encoding.UTF8, "text/plain");
                request.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "hello.txt" };
                request.Headers.Add("X-Piping", "custom-value");
                // A sender must not overwrite server-set receiver headers.
                request.Headers.Add("X-Content-Type-Options", "unsafe");
                request.Headers.Add("X-Robots-Tag", "all");
                request.Headers.Add("Access-Control-Allow-Origin", "https://evil.example");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Source.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                return await response.Content.ReadAsStringAsync(Source.Token);
            });
            var receiver = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/header-forwarding-test");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Source.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                // Issue #4 (Content-Length not set) does not reproduce on the
                // ASP.NET Core line when the sender sends Content-Length.
                Assert.AreEqual((long)Encoding.UTF8.GetByteCount(message), response.Content.Headers.ContentLength);
                Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
                Assert.AreEqual("hello.txt", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
                Assert.IsTrue(response.Headers.TryGetValues("X-Piping", out var xPiping));
                Assert.AreEqual("custom-value", xPiping.Single());
                Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowOrigin));
                Assert.AreEqual("*", allowOrigin.Single());
                Assert.IsTrue(response.Headers.TryGetValues("X-Robots-Tag", out var robotsTag));
                Assert.AreEqual("none", robotsTag.Single());
                Assert.IsTrue(response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff));
                Assert.AreEqual("nosniff", nosniff.Single());
                Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Expose-Headers", out var exposeHeaders));
                StringAssert.Contains(exposeHeaders.Single(), "X-Piping");
                return await response.Content.ReadAsStringAsync(Source.Token);
            });
            await Task.WhenAll(sender, receiver);
            Assert.AreEqual(message, await receiver);
        }
        [TestMethod, TestCategory("Example")]
        public async Task VersionEndsWithNewlineAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/version");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.IsTrue(body.EndsWith("\n", StringComparison.Ordinal), body);
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowOrigin));
            Assert.AreEqual("*", allowOrigin.Single());
        }
        [TestMethod, TestCategory("Example")]
        public async Task OptionsOnPipePathAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Options, "/some/path");
            request.Headers.Add("Access-Control-Request-Private-Network", "true");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Headers", out var allowHeaders));
            StringAssert.Contains(allowHeaders.Single(), "X-Piping");
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Private-Network", out var privateNetwork));
            Assert.AreEqual("true", privateNetwork.Single());
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Expose-Headers", out var exposeHeaders));
            Assert.AreEqual("Access-Control-Allow-Headers", exposeHeaders.Single());
            Assert.AreEqual(0L, response.Content.Headers.ContentLength);
        }
        [TestMethod, TestCategory("Example")]
        public async Task PostToReservedRootAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/");
            request.Content = new StringContent("hello");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(Source.Token), "reserved path");
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowOrigin));
            Assert.AreEqual("*", allowOrigin.Single());
        }
        [TestMethod, TestCategory("Example")]
        public async Task ContentRangeIsRejectedAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Put, "/content-range-test");
            request.Content = new StringContent("hello");
            request.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4, 5);
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(Source.Token), "Content-Range is not supported");
        }
        [TestMethod, TestCategory("Example")]
        public async Task InvalidNIsRejectedAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/invalid-n-test?n=abc");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        [TestMethod, TestCategory("Example")]
        public async Task TextHtmlIsRewrittenToTextPlainAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/html-rewrite-test");
                request.Content = new StringContent("<b>hello</b>", Encoding.UTF8, "text/html");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Source.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                return await response.Content.ReadAsStringAsync(Source.Token);
            });
            var receiver = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/html-rewrite-test");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Source.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
                Assert.AreEqual("utf-8", response.Content.Headers.ContentType?.CharSet);
                return await response.Content.ReadAsStringAsync(Source.Token);
            });
            await Task.WhenAll(sender, receiver);
            Assert.AreEqual("<b>hello</b>", await receiver);
        }
        [TestMethod, TestCategory("Example")]
        public async Task ReservedPathsAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            using (var request = new HttpRequestMessage(HttpMethod.Get, "/favicon.ico"))
            using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token))
                Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            using (var request = new HttpRequestMessage(HttpMethod.Get, "/noscript"))
            using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token))
                Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
            using (var request = new HttpRequestMessage(HttpMethod.Post, "/noscript"))
            {
                request.Content = new StringContent("hello");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            }
            using (var request = new HttpRequestMessage(HttpMethod.Get, "/help"))
            using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
                Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowOrigin));
                Assert.AreEqual("*", allowOrigin.Single());
            }
        }
        [TestMethod, TestCategory("Example")]
        public async Task ServiceWorkerReceiverIsRejectedAsync()
        {
            using var Source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/service-worker-test");
            request.Headers.Add("Service-Worker", "script");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, Source.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(Source.Token), "Service Worker registration is rejected.");
        }
    }
}
