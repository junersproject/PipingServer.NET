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
                return await response.Content.ReadAsStringAsync(Source.Token);
            });
            await Task.WhenAll(sender, receiver);
            Assert.AreEqual(message, await receiver);
        }
        [TestMethod, TestCategory("Example")]
        public async Task VersionEndsWithNewlineAsync()
        {
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/version");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, default);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.IsTrue(body.EndsWith("\n", StringComparison.Ordinal), body);
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowOrigin));
            Assert.AreEqual("*", allowOrigin.Single());
        }
        [TestMethod, TestCategory("Example")]
        public async Task OptionsOnPipePathAsync()
        {
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Options, "/some/path");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, default);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Headers", out var allowHeaders));
            StringAssert.Contains(allowHeaders.Single(), "X-Piping");
        }
        [TestMethod, TestCategory("Example")]
        public async Task PostToReservedRootAsync()
        {
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/");
            request.Content = new StringContent("hello");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, default);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reserved path");
        }
        [TestMethod, TestCategory("Example")]
        public async Task ContentRangeIsRejectedAsync()
        {
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Put, "/content-range-test");
            request.Content = new StringContent("hello");
            request.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4, 5);
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, default);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Content-Range is not supported");
        }
        [TestMethod, TestCategory("Example")]
        public async Task InvalidNIsRejectedAsync()
        {
            var Client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/invalid-n-test?n=abc");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, default);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }
}
