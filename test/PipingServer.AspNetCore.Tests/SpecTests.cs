using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PipingServer.AspNetCore.Tests
{
    [TestClass]
    public class SpecTests
    {
        [TestMethod]
        public async Task VersionAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync("/version", source.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.AreEqual("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            StringAssert.EndsWith(body, "\n");
            Assert.AreEqual("1.0.0-alpha.2\n", body);
        }

        [TestMethod]
        public async Task HelpAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync("/help", source.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.AreEqual("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            StringAssert.StartsWith(body, "Help for Piping Server 1.0.0-alpha.2\n");
            StringAssert.Contains(body, "curl http://localhost/mypath");
            StringAssert.Contains(body, "curl -T myfile http://localhost/mypath");
        }

        [TestMethod]
        public async Task IndexAndNoscriptAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var response = await app.Client.GetAsync("/", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                StringAssert.Contains(body, "Piping Server");
                StringAssert.Contains(body, "/noscript");
            }
            using (var response = await app.Client.GetAsync("/noscript?path=abc123&mode=text", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
                StringAssert.Contains(
                    response.Headers.GetValues("Content-Security-Policy").Single(), "default-src 'none'");
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                StringAssert.Contains(body, "File transfer without JavaScript");
                StringAssert.Contains(body, "action=\"/abc123\"");
                StringAssert.Contains(body, "name=\"input_text\"");
            }
        }

        [TestMethod]
        public async Task FaviconAndRobotsAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var favicon = await app.Client.GetAsync("/favicon.ico", source.Token);
            Assert.AreEqual(HttpStatusCode.NoContent, favicon.StatusCode);
            using var robots = await app.Client.GetAsync("/robots.txt", source.Token);
            Assert.AreEqual(HttpStatusCode.NotFound, robots.StatusCode);
            Assert.AreEqual(0L, robots.Content.Headers.ContentLength);
        }

        [TestMethod]
        [DataRow("/")]
        [DataRow("/noscript")]
        [DataRow("/version")]
        [DataRow("/help")]
        [DataRow("/favicon.ico")]
        [DataRow("/robots.txt")]
        public async Task PostToReservedPathIsRejectedAsync(string path)
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Content = new StringContent("hello");
            using var response = await app.Client.SendAsync(request, source.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual(
                $"[ERROR] Cannot send to the reserved path '{path}'. (e.g. '/mypath123')\n",
                await TestUtil.ReadStringAsync(response, source.Token));
        }

        [TestMethod]
        public async Task OptionsAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            foreach (var path in new[] { "/some/path", "/version", "/" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Options, path);
                request.Headers.Add("Access-Control-Request-Private-Network", "true");
                using var response = await app.Client.SendAsync(request, source.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
                Assert.AreEqual("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
                Assert.AreEqual("GET, HEAD, POST, PUT, OPTIONS",
                    response.Headers.GetValues("Access-Control-Allow-Methods").Single());
                Assert.AreEqual("Content-Type, Content-Disposition, X-Piping",
                    response.Headers.GetValues("Access-Control-Allow-Headers").Single());
                Assert.AreEqual("true",
                    response.Headers.GetValues("Access-Control-Allow-Private-Network").Single());
                Assert.AreEqual("Access-Control-Allow-Headers",
                    response.Headers.GetValues("Access-Control-Expose-Headers").Single());
                Assert.AreEqual("86400", response.Headers.GetValues("Access-Control-Max-Age").Single());
                Assert.AreEqual("Access-Control-Request-Private-Network",
                    response.Headers.GetValues("Vary").Single());
                Assert.AreEqual(0L, response.Content.Headers.ContentLength);
            }
        }

        [TestMethod]
        public async Task UnsupportedMethodAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Delete, "/some/path");
            using var response = await app.Client.SendAsync(request, source.Token);
            Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            CollectionAssert.AreEqual(
                new[] { "GET", "HEAD", "POST", "PUT", "OPTIONS" },
                response.Content.Headers.Allow.ToArray());
            Assert.AreEqual("[ERROR] Unsupported method: DELETE.\n",
                await TestUtil.ReadStringAsync(response, source.Token));
        }

        [TestMethod]
        public async Task HeadReservedAndPipeAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var request = new HttpRequestMessage(HttpMethod.Head, "/version"))
            using (var response = await app.Client.SendAsync(request, source.Token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Content.Headers.ContentLength > 0);
                Assert.AreEqual(string.Empty, await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var request = new HttpRequestMessage(HttpMethod.Head, "/some/path"))
            using (var response = await app.Client.SendAsync(request, source.Token))
                Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        }

        [TestMethod]
        public async Task SenderFirstTransferAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var senderTask = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/hello");
                request.Content = new StringContent("hello world", Encoding.UTF8, "text/plain");
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            await Task.Delay(300, source.Token);
            using var receiverResponse = await app.Client.GetAsync(
                "/hello", HttpCompletionOption.ResponseHeadersRead, source.Token);
            Assert.AreEqual(HttpStatusCode.OK, receiverResponse.StatusCode);
            Assert.AreEqual("hello world", await TestUtil.ReadStringAsync(receiverResponse, source.Token));
            var sender = await senderTask;
            Assert.AreEqual(
                "[INFO] Waiting for 1 receiver(s)...\n" +
                "[INFO] A receiver was connected.\n" +
                "[INFO] Start sending to 1 receiver(s)!\n" +
                "[INFO] Sent successfully!\n" +
                "[INFO] All receiver(s) was/were received successfully.\n",
                sender);
        }

        [TestMethod]
        public async Task ReceiverFirstTransferAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var receiver = Task.Run(async () =>
            {
                using var response = await app.Client.GetAsync(
                    "/hello", HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            await Task.Delay(200, source.Token);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/hello");
            request.Content = new StringContent("hello world", Encoding.UTF8, "text/plain");
            using var senderResponse = await app.Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, source.Token);
            var sender = await TestUtil.ReadStringAsync(senderResponse, source.Token);
            Assert.AreEqual("hello world", await receiver);
            Assert.AreEqual(
                "[INFO] Waiting for 1 receiver(s)...\n" +
                "[INFO] 1 receiver(s) has/have been connected.\n" +
                "[INFO] Start sending to 1 receiver(s)!\n" +
                "[INFO] Sent successfully!\n" +
                "[INFO] All receiver(s) was/were received successfully.\n",
                sender);
        }

        [TestMethod]
        public async Task HeaderForwardingAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var content = new StringContent("hello", Encoding.UTF8, "text/plain");
            content.Headers.ContentDisposition =
                new ContentDispositionHeaderValue("attachment") { FileName = "hello.txt" };
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/headers", content, source.Token,
                configureSender: request =>
                {
                    request.Headers.Add("X-Piping", "custom-value");
                    // Sender must not overwrite server-set receiver headers.
                    request.Headers.Add("Access-Control-Allow-Origin", "https://evil.example");
                    request.Headers.Add("X-Robots-Tag", "all");
                });
            using (receiverResponse)
            {
                Assert.AreEqual("hello", receiver);
                // Issue #4 (Content-Length not set) does not reproduce when
                // the sender sends Content-Length.
                Assert.AreEqual(5L, receiverResponse.Content.Headers.ContentLength);
                Assert.AreEqual("text/plain", receiverResponse.Content.Headers.ContentType?.MediaType);
                Assert.AreEqual("hello.txt",
                    receiverResponse.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
                Assert.AreEqual("custom-value", receiverResponse.Headers.GetValues("X-Piping").Single());
                Assert.AreEqual("X-Piping",
                    receiverResponse.Headers.GetValues("Access-Control-Expose-Headers").Single());
                Assert.AreEqual("*",
                    receiverResponse.Headers.GetValues("Access-Control-Allow-Origin").Single());
                Assert.AreEqual("none", receiverResponse.Headers.GetValues("X-Robots-Tag").Single());
            }
        }

        [TestMethod]
        public async Task AbsentForwardedHeadersAreOmittedAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            // No Content-Type, Content-Disposition, or X-Piping on the
            // sender: the receiver must not get empty stand-ins for them.
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello"));
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/no-headers", content, source.Token);
            using (receiverResponse)
            {
                Assert.AreEqual("hello", receiver);
                Assert.AreEqual(5L, receiverResponse.Content.Headers.ContentLength);
                Assert.IsNull(receiverResponse.Content.Headers.ContentType);
                Assert.IsNull(receiverResponse.Content.Headers.ContentDisposition);
                Assert.IsFalse(receiverResponse.Content.Headers.Contains("Content-Type"));
                Assert.IsFalse(receiverResponse.Content.Headers.Contains("Content-Disposition"));
                Assert.IsFalse(receiverResponse.Headers.Contains("X-Piping"));
                Assert.IsFalse(
                    receiverResponse.Headers.Contains("Access-Control-Expose-Headers"));
            }
        }

        [TestMethod]
        public async Task TextHtmlIsRewrittenAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/html",
                new StringContent("<b>hello</b>", Encoding.UTF8, "text/html"), source.Token);
            using (receiverResponse)
            {
                Assert.AreEqual("<b>hello</b>", receiver);
                Assert.AreEqual("text/plain", receiverResponse.Content.Headers.ContentType?.MediaType);
                Assert.AreEqual("utf-8", receiverResponse.Content.Headers.ContentType?.CharSet);
            }
        }

        [TestMethod]
        public async Task MultipleReceiversAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var receivers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                using var response = await app.Client.GetAsync(
                    "/multi?n=2", HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token)).ToArray();
            using var request = new HttpRequestMessage(HttpMethod.Put, "/multi?n=2");
            request.Content = new StringContent("for both", Encoding.UTF8, "text/plain");
            using var senderResponse = await app.Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, source.Token);
            var sender = await TestUtil.ReadStringAsync(senderResponse, source.Token);
            CollectionAssert.AreEqual(new[] { "for both", "for both" }, await Task.WhenAll(receivers));
            StringAssert.Contains(sender, "[INFO] Start sending to 2 receiver(s)!\n");
            StringAssert.Contains(sender, "[INFO] All receiver(s) was/were received successfully.\n");
        }

        [TestMethod]
        public async Task InvalidNAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/x?n=abc"))
            {
                request.Content = new StringContent("hello");
                using var response = await app.Client.SendAsync(request, source.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] Invalid \"n\" query parameter\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var response = await app.Client.GetAsync("/x?n=abc", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] Invalid query parameter \"n\"\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var response = await app.Client.GetAsync("/x?n=0", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] n should > 0, but n = 0.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var response = await app.Client.GetAsync("/x?n=-1", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] n should > 0, but n = -1.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
        }

        [TestMethod]
        public async Task ContentRangeAndServiceWorkerRejectedAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/range"))
            {
                request.Content = new StringContent("hello");
                request.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4, 5);
                using var response = await app.Client.SendAsync(request, source.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] Content-Range is not supported for now in PUT\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var request = new HttpRequestMessage(HttpMethod.Get, "/sw"))
            {
                request.Headers.Add("Service-Worker", "script");
                using var response = await app.Client.SendAsync(request, source.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] Service Worker registration is rejected.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
        }

        [TestMethod]
        public async Task MultipartTransferAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var multipart = new MultipartFormDataContent();
            var file = new StringContent("file body", Encoding.UTF8, "text/plain");
            multipart.Add(file, "input_file", "hello.txt");
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/multipart", multipart, source.Token,
                configureSender: request => request.Headers.Add("X-Piping", "outer"));
            using (receiverResponse)
            {
                Assert.AreEqual("file body", receiver);
                Assert.AreEqual("text/plain", receiverResponse.Content.Headers.ContentType?.MediaType);
                StringAssert.Contains(
                    receiverResponse.Content.Headers.ContentDisposition?.ToString() ?? string.Empty,
                    "hello.txt");
                Assert.AreEqual("outer", receiverResponse.Headers.GetValues("X-Piping").Single());
            }
        }

        [TestMethod]
        public async Task MultipartNonAsciiFilenameAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var multipart = new MultipartFormDataContent();
            var file = new StringContent("file body", Encoding.UTF8, "text/plain");
            multipart.Add(file, "input_file", "\u65e5\u672c\u8a9e.txt");
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/multipart-utf8", multipart, source.Token);
            using (receiverResponse)
            {
                Assert.AreEqual("file body", receiver);
                var disposition = receiverResponse.Content.Headers.ContentDisposition?.ToString()
                    ?? string.Empty;
                Assert.IsTrue(disposition.All(c => c <= '~'), disposition);
                StringAssert.Contains(disposition, ".txt");
            }
        }

        [TestMethod]
        public async Task CaseSensitivePathsAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var wrongSource = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var wrongReceiver = Task.Run(async () =>
            {
                try
                {
                    using var response = await app.Client.GetAsync(
                        "/casepath", HttpCompletionOption.ResponseHeadersRead, wrongSource.Token);
                    return await TestUtil.ReadStringAsync(response, wrongSource.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or HttpRequestException)
                {
                    return null;
                }
            }, source.Token);
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/CasePath",
                new StringContent("case", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                Assert.AreEqual("case", receiver);
            wrongSource.Cancel();
            Assert.IsNull(await wrongReceiver);
        }

        [TestMethod]
        public async Task BasePathMountAsync()
        {
            await using var app = await TestApp.CreateAsync(pattern: "/piping");
            using var source = TestUtil.Timeout();
            using (var response = await app.Client.GetAsync("/piping/version", source.Token))
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            using (var response = await app.Client.GetAsync("/piping/help", source.Token))
            {
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                StringAssert.Contains(body, "curl http://localhost/piping/mypath");
            }
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/piping/hello",
                new StringContent("mounted", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                Assert.AreEqual("mounted", receiver);
        }

        [TestMethod]
        public async Task WaitingTimeoutAsync()
        {
            await using var app = await TestApp.CreateAsync(
                configure: options => options.WaitingTimeout = TimeSpan.FromMilliseconds(300));
            using var source = TestUtil.Timeout();
            using (var response = await app.Client.GetAsync("/nobody", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] Waiting for a sender timed out.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/nobody"))
            {
                request.Content = new StringContent("hello");
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                StringAssert.Contains(body, "[ERROR] Waiting for receiver(s) timed out.\n");
            }
            // Path is reusable after timeouts.
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/nobody",
                new StringContent("again", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                Assert.AreEqual("again", receiver);
        }
        [TestMethod]
        public async Task NoscriptLeadingSlashPathIsNotProtocolRelativeAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync(
                "/noscript?path=/attacker.example/steal&mode=file", source.Token);
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            StringAssert.Contains(body, "action=\"/attacker.example/steal\"");
            Assert.IsFalse(body.Contains("action=\"//", StringComparison.Ordinal));
            StringAssert.Contains(
                response.Headers.GetValues("Content-Security-Policy").Single(),
                "form-action 'self'");
        }

        [TestMethod]
        public async Task MultipleMountsAreIsolatedAsync()
        {
            await using var app = await TestApp.CreateAsync("/public", secondPattern: "/private");
            using var source = TestUtil.Timeout();
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/public/hello");
                request.Content = new StringContent("secret", Encoding.UTF8, "text/plain");
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            await Task.Delay(300, source.Token);
            // Same relative path under another mount must not connect.
            using var privateCts = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            privateCts.CancelAfter(TimeSpan.FromMilliseconds(500));
            var privateReceiver = app.Client.GetAsync(
                "/private/hello", HttpCompletionOption.ResponseHeadersRead, privateCts.Token);
            using var receiverResponse = await app.Client.GetAsync(
                "/public/hello", HttpCompletionOption.ResponseHeadersRead, source.Token);
            Assert.AreEqual("secret", await TestUtil.ReadStringAsync(receiverResponse, source.Token));
            StringAssert.Contains(await sender, "[INFO] Sent successfully!");
            try
            {
                using var privateResponse = await privateReceiver;
                Assert.AreNotEqual("secret",
                    await TestUtil.ReadStringAsync(privateResponse, source.Token));
            }
            catch (Exception e) when (e is TaskCanceledException or HttpRequestException)
            {
                // Expected: client cancellation surfaces differently per transport.
            }
        }

        [TestMethod]
        public async Task EmptyBodyAndMultipleXPipingAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/empty", new ByteArrayContent(Array.Empty<byte>()), source.Token,
                configureSender: request =>
                {
                    request.Headers.Add("X-Piping", "one");
                    request.Headers.Add("X-Piping", "two");
                });
            using (receiverResponse)
            {
                Assert.AreEqual(string.Empty, receiver);
                Assert.AreEqual(0L, receiverResponse.Content.Headers.ContentLength);
                CollectionAssert.AreEqual(
                    new[] { "one", "two" },
                    receiverResponse.Headers.GetValues("X-Piping").ToArray());
            }
        }

        [TestMethod]
        public async Task MultipartWithoutBoundaryIsRejectedImmediatelyAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/upload");
            request.Content = new StringContent("not multipart", Encoding.UTF8, "multipart/form-data");
            using var response = await app.Client.SendAsync(request, source.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.AreEqual("[ERROR] Failed to parse multipart/form-data.\n",
                await TestUtil.ReadStringAsync(response, source.Token));
        }

    }
}
