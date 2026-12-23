using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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

        // A receiver over a raw socket: closing it really closes the
        // connection (HttpClient may drain the body to reuse it, which
        // would hide the abort from the server).
        static async Task RawReceiverAbortAfterFirstChunkAsync(
            Uri baseAddress, string path, CancellationToken token)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(baseAddress.Host, baseAddress.Port, token);
            await using var stream = tcp.GetStream();
            var request = Encoding.ASCII.GetBytes(
                $"GET {path} HTTP/1.1\r\nHost: {baseAddress.Authority}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(request, token);
            var received = new StringBuilder();
            var buffer = new byte[1024];
            while (!received.ToString().Contains("first-", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, token);
                Assert.IsTrue(read > 0, "connection closed before first chunk");
                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            tcp.Client.LingerState = new LingerOption(true, 0);
            tcp.Close();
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
            var aborting = RawReceiverAbortAfterFirstChunkAsync(
                app.BaseAddress!, "/abort-one?n=2", source.Token);
            using var survivorResponse = await app.Client.GetAsync(
                "/abort-one?n=2", HttpCompletionOption.ResponseHeadersRead, source.Token);
            await using var survivorStream =
                await survivorResponse.Content.ReadAsStreamAsync(source.Token);
            Assert.AreEqual("first-", await ReadExactlyStringAsync(survivorStream, 6, source.Token));
            await aborting;
            await Task.Delay(500, source.Token);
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
            // Raw sender socket: HttpClient does not surface the final
            // response while its upload is still gated, so observe the
            // sender response directly. The second chunk is never sent;
            // the response must still end once every receiver is gone.
            using var senderTcp = new TcpClient();
            await senderTcp.ConnectAsync(app.BaseAddress!.Host, app.BaseAddress.Port, source.Token);
            await using var senderStream = senderTcp.GetStream();
            var senderHead = Encoding.ASCII.GetBytes(
                "PUT /abort-all HTTP/1.1\r\n" +
                $"Host: {app.BaseAddress.Authority}\r\n" +
                "Transfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
                "6\r\nfirst-\r\n");
            await senderStream.WriteAsync(senderHead, source.Token);
            var senderReceived = new StringBuilder();
            var senderReader = Task.Run(async () =>
            {
                var buffer = new byte[1024];
                while (!senderReceived.ToString().Contains(
                           "All receiver(s) was/were aborted halfway.", StringComparison.Ordinal))
                {
                    var read = await senderStream.ReadAsync(buffer, source.Token);
                    if (read == 0)
                        break;
                    senderReceived.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                return senderReceived.ToString();
            }, source.Token);
            await RawReceiverAbortAfterFirstChunkAsync(app.BaseAddress!, "/abort-all", source.Token);
            var senderBody = await senderReader;
            StringAssert.Contains(senderBody, "[INFO] A receiver aborted.\n");
            StringAssert.Contains(senderBody, "[INFO] All receiver(s) was/were aborted halfway.\n");
        }

        [TestMethod]
        public async Task SlowReceiverBackpressuresSenderOverHttpAsync()
        {
            await using var app = await TestApp.CreateAsync(useKestrel: true);
            using var source = TestUtil.Timeout(30);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstChunk = new byte[32 * 1024 * 1024];
            Array.Fill(firstChunk, (byte)1);
            var content = new LargeGatedContent(firstChunk, gate.Task);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/backpressure?n=2");
                request.Content = content;
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            // Fast receiver drains continuously.
            var fast = Task.Run(async () =>
            {
                using var response = await app.Client.GetAsync(
                    "/backpressure?n=2", HttpCompletionOption.ResponseHeadersRead, source.Token);
                await using var stream = await response.Content.ReadAsStreamAsync(source.Token);
                var buffer = new byte[64 * 1024];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, source.Token)) > 0)
                    total += read;
                return total;
            }, source.Token);
            // Slow receiver takes the headers and then does not read.
            using var slowResponse = await app.Client.GetAsync(
                "/backpressure?n=2", HttpCompletionOption.ResponseHeadersRead, source.Token);
            Assert.AreEqual(HttpStatusCode.OK, slowResponse.StatusCode);
            // The sender upload must stall: the server may not advance past
            // what the slow receiver has accepted.
            var firstWrite = await Task.WhenAny(
                content.FirstWriteCompleted, Task.Delay(TimeSpan.FromSeconds(2), source.Token));
            Assert.AreNotSame(content.FirstWriteCompleted, firstWrite,
                "Sender upload completed despite the slow receiver not reading.");
            // Let the slow receiver drain; the upload then proceeds.
            var slow = Task.Run(async () =>
            {
                await using var stream = await slowResponse.Content.ReadAsStreamAsync(source.Token);
                var buffer = new byte[64 * 1024];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, source.Token)) > 0)
                    total += read;
                return total;
            }, source.Token);
            await content.FirstWriteCompleted.WaitAsync(source.Token);
            gate.SetResult();
            Assert.AreEqual((long)firstChunk.Length + 4, await fast);
            Assert.AreEqual((long)firstChunk.Length + 4, await slow);
            StringAssert.Contains(await sender, "[INFO] Sent successfully!\n");
        }

        sealed class LargeGatedContent : HttpContent
        {
            readonly byte[] first;
            readonly Task gate;
            readonly TaskCompletionSource firstWriteCompleted =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public LargeGatedContent(byte[] first, Task gate)
            {
                this.first = first;
                this.gate = gate;
            }

            public Task FirstWriteCompleted => firstWriteCompleted.Task;

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => await SerializeToStreamAsync(stream, context, CancellationToken.None);

            protected override async Task SerializeToStreamAsync(
                Stream stream, TransportContext? context, CancellationToken cancellationToken)
            {
                await stream.WriteAsync(first, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                firstWriteCompleted.TrySetResult();
                await gate.WaitAsync(cancellationToken);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("tail"), cancellationToken);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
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
