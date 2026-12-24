using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Assertions.Enums;

namespace PipingServer.AspNetCore.Tests
{
    public class SpecTests
    {
        [Test]
        public async Task VersionAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync("/version", source.Token);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/plain");
            await Assert.That(response.Headers.GetValues("Access-Control-Allow-Origin").Single())
                .IsEqualTo("*");
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            await Assert.That(body).EndsWith("\n");
            await Assert.That(body).IsEqualTo("1.0.0-alpha.4\n");
        }

        [Test]
        public async Task HelpAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync("/help", source.Token);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/plain");
            await Assert.That(response.Headers.GetValues("Access-Control-Allow-Origin").Single())
                .IsEqualTo("*");
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            await Assert.That(body).StartsWith("Help for Piping Server 1.0.0-alpha.4\n");
            await Assert.That(body).Contains("curl http://localhost/mypath");
            await Assert.That(body).Contains("curl -T myfile http://localhost/mypath");
        }

        [Test]
        public async Task IndexAndNoscriptAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var response = await app.Client.GetAsync("/", source.Token))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/html");
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                await Assert.That(body).Contains("Piping Server");
                await Assert.That(body).Contains("/noscript");
            }
            using (var response = await app.Client.GetAsync("/noscript?path=abc123&mode=text", source.Token))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/html");
                await Assert.That(response.Headers.GetValues("Content-Security-Policy").Single())
                    .Contains("default-src 'none'");
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                await Assert.That(body).Contains("File transfer without JavaScript");
                await Assert.That(body).Contains("action=\"/abc123\"");
                await Assert.That(body).Contains("name=\"input_text\"");
            }
        }

        [Test]
        public async Task FaviconAndRobotsAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var favicon = await app.Client.GetAsync("/favicon.ico", source.Token);
            await Assert.That(favicon.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            using var robots = await app.Client.GetAsync("/robots.txt", source.Token);
            await Assert.That(robots.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(robots.Content.Headers.ContentLength).IsEqualTo(0L);
        }

        [Test]
        [Arguments("/")]
        [Arguments("/noscript")]
        [Arguments("/version")]
        [Arguments("/help")]
        [Arguments("/favicon.ico")]
        [Arguments("/robots.txt")]
        public async Task PostToReservedPathIsRejectedAsync(string path)
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Content = new StringContent("hello");
            using var response = await app.Client.SendAsync(request, source.Token);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                .IsEqualTo($"[ERROR] Cannot send to the reserved path '{path}'. (e.g. '/mypath123')\n");
        }

        [Test]
        public async Task OptionsAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            foreach (var path in new[] { "/some/path", "/version", "/" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Options, path);
                request.Headers.Add("Access-Control-Request-Private-Network", "true");
                using var response = await app.Client.SendAsync(request, source.Token);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(path);
                await Assert.That(response.Headers.GetValues("Access-Control-Allow-Origin").Single())
                    .IsEqualTo("*");
                await Assert.That(response.Headers.GetValues("Access-Control-Allow-Methods").Single())
                    .IsEqualTo("GET, HEAD, POST, PUT, OPTIONS");
                await Assert.That(response.Headers.GetValues("Access-Control-Allow-Headers").Single())
                    .IsEqualTo("Content-Type, Content-Disposition, X-Piping");
                await Assert.That(response.Headers.GetValues("Access-Control-Allow-Private-Network").Single())
                    .IsEqualTo("true");
                await Assert.That(response.Headers.GetValues("Access-Control-Expose-Headers").Single())
                    .IsEqualTo("Access-Control-Allow-Headers");
                await Assert.That(response.Headers.GetValues("Access-Control-Max-Age").Single())
                    .IsEqualTo("86400");
                await Assert.That(response.Headers.GetValues("Vary").Single())
                    .IsEqualTo("Access-Control-Request-Private-Network");
                await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(0L);
            }
        }

        [Test]
        public async Task UnsupportedMethodAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Delete, "/some/path");
            using var response = await app.Client.SendAsync(request, source.Token);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
            await Assert.That(response.Content.Headers.Allow.ToArray())
                .IsEquivalentTo(new[] { "GET", "HEAD", "POST", "PUT", "OPTIONS" }, CollectionOrdering.Matching);
            await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                .IsEqualTo("[ERROR] Unsupported method: DELETE.\n");
        }

        [Test]
        public async Task HeadReservedAndPipeAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var request = new HttpRequestMessage(HttpMethod.Head, "/version"))
            using (var response = await app.Client.SendAsync(request, source.Token))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(response.Content.Headers.ContentLength > 0).IsTrue();
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo(string.Empty);
            }
            using (var request = new HttpRequestMessage(HttpMethod.Head, "/some/path"))
            using (var response = await app.Client.SendAsync(request, source.Token))
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        }

        [Test]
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
            await Assert.That(receiverResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await TestUtil.ReadStringAsync(receiverResponse, source.Token))
                .IsEqualTo("hello world");
            var sender = await senderTask;
            await Assert.That(sender).IsEqualTo("[INFO] Waiting for 1 receiver(s)...\n" +
                "[INFO] A receiver was connected.\n" +
                "[INFO] Start sending to 1 receiver(s)!\n" +
                "[INFO] Sent successfully!\n" +
                "[INFO] All receiver(s) was/were received successfully.\n");
        }

        [Test]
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
            await Assert.That(await receiver).IsEqualTo("hello world");
            await Assert.That(sender).IsEqualTo("[INFO] Waiting for 1 receiver(s)...\n" +
                "[INFO] 1 receiver(s) has/have been connected.\n" +
                "[INFO] Start sending to 1 receiver(s)!\n" +
                "[INFO] Sent successfully!\n" +
                "[INFO] All receiver(s) was/were received successfully.\n");
        }

        [Test]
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
                await Assert.That(receiver).IsEqualTo("hello");
                // Issue #4 (Content-Length not set) does not reproduce when
                // the sender sends Content-Length.
                await Assert.That(receiverResponse.Content.Headers.ContentLength).IsEqualTo(5L);
                await Assert.That(receiverResponse.Content.Headers.ContentType?.MediaType)
                    .IsEqualTo("text/plain");
                await Assert.That(receiverResponse.Content.Headers.ContentDisposition?.FileName?.Trim('"'))
                    .IsEqualTo("hello.txt");
                await Assert.That(receiverResponse.Headers.GetValues("X-Piping").Single())
                    .IsEqualTo("custom-value");
                await Assert.That(receiverResponse.Headers.GetValues("Access-Control-Expose-Headers").Single())
                    .IsEqualTo("X-Piping");
                await Assert.That(receiverResponse.Headers.GetValues("Access-Control-Allow-Origin").Single())
                    .IsEqualTo("*");
                await Assert.That(receiverResponse.Headers.GetValues("X-Robots-Tag").Single())
                    .IsEqualTo("none");
            }
        }

        [Test]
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
                await Assert.That(receiver).IsEqualTo("hello");
                await Assert.That(receiverResponse.Content.Headers.ContentLength).IsEqualTo(5L);
                await Assert.That(receiverResponse.Content.Headers.ContentType).IsNull();
                await Assert.That(receiverResponse.Content.Headers.ContentDisposition).IsNull();
                await Assert.That(receiverResponse.Content.Headers.Contains("Content-Type")).IsFalse();
                await Assert.That(receiverResponse.Content.Headers.Contains("Content-Disposition")).IsFalse();
                await Assert.That(receiverResponse.Headers.Contains("X-Piping")).IsFalse();
                await Assert.That(receiverResponse.Headers.Contains("Access-Control-Expose-Headers"))
                    .IsFalse();
            }
        }

        [Test]
        public async Task TextHtmlIsRewrittenAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/html",
                new StringContent("<b>hello</b>", Encoding.UTF8, "text/html"), source.Token);
            using (receiverResponse)
            {
                await Assert.That(receiver).IsEqualTo("<b>hello</b>");
                await Assert.That(receiverResponse.Content.Headers.ContentType?.MediaType)
                    .IsEqualTo("text/plain");
                await Assert.That(receiverResponse.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
            }
        }

        [Test]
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
            await Assert.That(await Task.WhenAll(receivers))
                .IsEquivalentTo(new[] { "for both", "for both" }, CollectionOrdering.Matching);
            await Assert.That(sender).Contains("[INFO] Start sending to 2 receiver(s)!\n");
            await Assert.That(sender).Contains("[INFO] All receiver(s) was/were received successfully.\n");
        }

        [Test]
        public async Task InvalidNAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/x?n=abc"))
            {
                request.Content = new StringContent("hello");
                using var response = await app.Client.SendAsync(request, source.Token);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo("[ERROR] Invalid \"n\" query parameter\n");
            }
            using (var response = await app.Client.GetAsync("/x?n=abc", source.Token))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo("[ERROR] Invalid query parameter \"n\"\n");
            }
            using (var response = await app.Client.GetAsync("/x?n=0", source.Token))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo("[ERROR] n should > 0, but n = 0.\n");
            }
            using (var response = await app.Client.GetAsync("/x?n=-1", source.Token))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo("[ERROR] n should > 0, but n = -1.\n");
            }
        }

        [Test]
        public async Task ContentRangeAndServiceWorkerRejectedAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/range"))
            {
                request.Content = new StringContent("hello");
                request.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4, 5);
                using var response = await app.Client.SendAsync(request, source.Token);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo("[ERROR] Content-Range is not supported for now in PUT\n");
            }
            using (var request = new HttpRequestMessage(HttpMethod.Get, "/sw"))
            {
                request.Headers.Add("Service-Worker", "script");
                using var response = await app.Client.SendAsync(request, source.Token);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo("[ERROR] Service Worker registration is rejected.\n");
            }
        }

        [Test]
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
                await Assert.That(receiver).IsEqualTo("file body");
                await Assert.That(receiverResponse.Content.Headers.ContentType?.MediaType)
                    .IsEqualTo("text/plain");
                await Assert.That(receiverResponse.Content.Headers.ContentDisposition?.ToString() ?? string.Empty)
                    .Contains("hello.txt");
                await Assert.That(receiverResponse.Headers.GetValues("X-Piping").Single()).IsEqualTo("outer");
            }
        }

        [Test]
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
                await Assert.That(receiver).IsEqualTo("file body");
                var disposition = receiverResponse.Content.Headers.ContentDisposition?.ToString()
                    ?? string.Empty;
                await Assert.That(disposition.All(c => c <= '~')).IsTrue().Because(disposition);
                await Assert.That(disposition).Contains(".txt");
            }
        }

        [Test]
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
                await Assert.That(receiver).IsEqualTo("case");
            wrongSource.Cancel();
            await Assert.That(await wrongReceiver).IsNull();
        }

        [Test]
        public async Task BasePathMountAsync()
        {
            await using var app = await TestApp.CreateAsync(pattern: "/piping");
            using var source = TestUtil.Timeout();
            using (var response = await app.Client.GetAsync("/piping/version", source.Token))
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using (var response = await app.Client.GetAsync("/piping/help", source.Token))
            {
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                await Assert.That(body).Contains("curl http://localhost/piping/mypath");
            }
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/piping/hello",
                new StringContent("mounted", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                await Assert.That(receiver).IsEqualTo("mounted");
        }

        [Test]
        public async Task WaitingTimeoutAsync()
        {
            await using var app = await TestApp.CreateAsync(
                configure: options => options.WaitingTimeout = TimeSpan.FromMilliseconds(300));
            using var source = TestUtil.Timeout();
            using (var response = await app.Client.GetAsync("/nobody", source.Token))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                    .IsEqualTo("[ERROR] Waiting for a sender timed out.\n");
            }
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/nobody"))
            {
                request.Content = new StringContent("hello");
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                var body = await TestUtil.ReadStringAsync(response, source.Token);
                await Assert.That(body).Contains("[ERROR] Waiting for receiver(s) timed out.\n");
            }
            // Path is reusable after timeouts.
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/nobody",
                new StringContent("again", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                await Assert.That(receiver).IsEqualTo("again");
        }
        [Test]
        public async Task NoscriptLeadingSlashPathIsNotProtocolRelativeAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var response = await app.Client.GetAsync(
                "/noscript?path=/attacker.example/steal&mode=file", source.Token);
            var body = await TestUtil.ReadStringAsync(response, source.Token);
            await Assert.That(body).Contains("action=\"/attacker.example/steal\"");
            await Assert.That(body.Contains("action=\"//", StringComparison.Ordinal)).IsFalse();
            await Assert.That(response.Headers.GetValues("Content-Security-Policy").Single())
                .Contains("form-action 'self'");
        }

        [Test]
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
            await Assert.That(await TestUtil.ReadStringAsync(receiverResponse, source.Token))
                .IsEqualTo("secret");
            await Assert.That(await sender).Contains("[INFO] Sent successfully!");
            try
            {
                using var privateResponse = await privateReceiver;
                await Assert.That(await TestUtil.ReadStringAsync(privateResponse, source.Token))
                    .IsNotEqualTo("secret");
            }
            catch (Exception e) when (e is TaskCanceledException or HttpRequestException)
            {
                // Expected: client cancellation surfaces differently per transport.
            }
        }

        [Test]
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
                await Assert.That(receiver).IsEqualTo(string.Empty);
                await Assert.That(receiverResponse.Content.Headers.ContentLength).IsEqualTo(0L);
                await Assert.That(receiverResponse.Headers.GetValues("X-Piping").ToArray())
                    .IsEquivalentTo(new[] { "one", "two" }, CollectionOrdering.Matching);
            }
        }

        [Test]
        public async Task MultipartWithoutBoundaryIsRejectedImmediatelyAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/upload");
            request.Content = new StringContent("not multipart", Encoding.UTF8, "multipart/form-data");
            using var response = await app.Client.SendAsync(request, source.Token);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(await TestUtil.ReadStringAsync(response, source.Token))
                .IsEqualTo("[ERROR] Failed to parse multipart/form-data.\n");
        }

    }
}
