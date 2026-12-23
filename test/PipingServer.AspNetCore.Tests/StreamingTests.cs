using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PipingServer.AspNetCore.Tests
{
    /// <summary>Streaming behavior against real Kestrel (TestServer buffers differently).</summary>
    [TestClass]
    public class StreamingTests
    {
        static async Task<string> ReadExactlyStringAsync(Stream stream, int count, CancellationToken token)
        {
            var buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer, token);
            return Encoding.UTF8.GetString(buffer);
        }

        [TestMethod]
        public async Task ReceiverGetsFirstChunkBeforeSenderCompletesAsync()
        {
            await using var app = await TestApp.CreateAsync(useKestrel: true);
            using var source = TestUtil.Timeout();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/stream");
                request.Content = new GatedContent("first-", "second", gate.Task);
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            using var receiverResponse = await app.Client.GetAsync(
                "/stream", HttpCompletionOption.ResponseHeadersRead, source.Token);
            Assert.AreEqual(HttpStatusCode.OK, receiverResponse.StatusCode);
            await using var stream = await receiverResponse.Content.ReadAsStreamAsync(source.Token);
            // The first chunk must arrive while the sender is still gated:
            // nothing is stored or buffered as a whole.
            Assert.AreEqual("first-", await ReadExactlyStringAsync(stream, 6, source.Token));
            gate.SetResult();
            Assert.AreEqual("second", await ReadExactlyStringAsync(stream, 6, source.Token));
            StringAssert.Contains(await sender, "[INFO] Sent successfully!\n");
        }

        [TestMethod]
        public async Task OneReceiverAbortsOthersContinueAsync()
        {
            await using var app = await TestApp.CreateAsync(useKestrel: true);
            using var source = TestUtil.Timeout();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/abort-one?n=2");
                request.Content = new GatedContent("first-", "second", gate.Task);
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            using var abortSource = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var aborting = Task.Run(async () =>
            {
                using var response = await app.Client.GetAsync(
                    "/abort-one?n=2", HttpCompletionOption.ResponseHeadersRead, abortSource.Token);
                await using var stream = await response.Content.ReadAsStreamAsync(abortSource.Token);
                Assert.AreEqual("first-", await ReadExactlyStringAsync(stream, 6, abortSource.Token));
                abortSource.Cancel();
            }, source.Token);
            using var survivorResponse = await app.Client.GetAsync(
                "/abort-one?n=2", HttpCompletionOption.ResponseHeadersRead, source.Token);
            await using var survivorStream =
                await survivorResponse.Content.ReadAsStreamAsync(source.Token);
            Assert.AreEqual("first-", await ReadExactlyStringAsync(survivorStream, 6, source.Token));
            await aborting;
            await Task.Delay(300, source.Token);
            gate.SetResult();
            Assert.AreEqual("second", await ReadExactlyStringAsync(survivorStream, 6, source.Token));
            var senderBody = await sender;
            StringAssert.Contains(senderBody, "[INFO] A receiver aborted.\n");
            StringAssert.Contains(senderBody, "[INFO] Sent successfully!\n");
            Assert.IsFalse(senderBody.Contains("All receiver(s) was/were received successfully."));
        }

        [TestMethod]
        public async Task AllReceiversAbortEndsSenderAsync()
        {
            await using var app = await TestApp.CreateAsync(useKestrel: true);
            using var source = TestUtil.Timeout();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/abort-all");
                request.Content = new GatedContent("first-", "second", gate.Task);
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            using var abortSource = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            using (var response = await app.Client.GetAsync(
                "/abort-all", HttpCompletionOption.ResponseHeadersRead, abortSource.Token))
            {
                await using var stream = await response.Content.ReadAsStreamAsync(abortSource.Token);
                Assert.AreEqual("first-", await ReadExactlyStringAsync(stream, 6, abortSource.Token));
                abortSource.Cancel();
            }
            // Sender is still gated, yet its response must end: every
            // receiver is gone.
            var senderBody = await sender;
            StringAssert.Contains(senderBody, "[INFO] A receiver aborted.\n");
            StringAssert.Contains(senderBody, "[INFO] All receiver(s) was/were aborted halfway.\n");
            gate.TrySetResult();
        }

        [TestMethod]
        public async Task SenderDisconnectBeforeEstablishedFreesPathAsync()
        {
            await using var app = await TestApp.CreateAsync(useKestrel: true);
            using var source = TestUtil.Timeout();
            using var senderSource = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/reuse");
                request.Content = new StringContent("hello");
                try
                {
                    using var response = await app.Client.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, senderSource.Token);
                    await TestUtil.ReadStringAsync(response, senderSource.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }, source.Token);
            await Task.Delay(300, source.Token);
            senderSource.Cancel();
            await sender;
            await Task.Delay(300, source.Token);
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/reuse",
                new StringContent("again", Encoding.UTF8, "text/plain"), source.Token);
            using (receiverResponse)
                Assert.AreEqual("again", receiver);
        }

        [TestMethod]
        public async Task SenderDisconnectMidTransferDropsReceiverAsync()
        {
            await using var app = await TestApp.CreateAsync(useKestrel: true);
            using var source = TestUtil.Timeout();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var senderSource = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/drop");
                var content = new GatedContent("first-", "second", gate.Task);
                content.Headers.ContentLength = 12;
                request.Content = content;
                try
                {
                    using var response = await app.Client.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, senderSource.Token);
                    await TestUtil.ReadStringAsync(response, senderSource.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (HttpRequestException)
                {
                }
            }, source.Token);
            using var receiverResponse = await app.Client.GetAsync(
                "/drop", HttpCompletionOption.ResponseHeadersRead, source.Token);
            Assert.AreEqual(12L, receiverResponse.Content.Headers.ContentLength);
            await using var stream = await receiverResponse.Content.ReadAsStreamAsync(source.Token);
            Assert.AreEqual("first-", await ReadExactlyStringAsync(stream, 6, source.Token));
            senderSource.Cancel();
            // Receiver must not see a clean, complete body.
            var completedCleanly = false;
            try
            {
                var rest = await ReadExactlyStringAsync(stream, 6, source.Token);
                completedCleanly = rest == "second";
            }
            catch (Exception e) when (e is IOException or HttpRequestException or EndOfStreamException)
            {
            }
            Assert.IsFalse(completedCleanly);
            gate.TrySetResult();
            await sender;
        }
    }
}
