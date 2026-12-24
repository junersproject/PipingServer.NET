using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PipingServer.AspNetCore.Tests
{
    /// <summary>Streaming behavior against real Kestrel (TestServer buffers differently).</summary>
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
                await Assert.That(read > 0).IsTrue().Because("connection closed before first chunk");
                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            tcp.Client.LingerState = new LingerOption(true, 0);
            tcp.Close();
        }

        [Test]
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
            await Assert.That(receiverResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await using var stream = await receiverResponse.Content.ReadAsStreamAsync(source.Token);
            // The first chunk must arrive while the sender is still gated:
            // nothing is stored or buffered as a whole.
            await Assert.That(await ReadExactlyStringAsync(stream, 6, source.Token)).IsEqualTo("first-");
            gate.SetResult();
            await Assert.That(await ReadExactlyStringAsync(stream, 6, source.Token)).IsEqualTo("second");
            await Assert.That(await sender).Contains("[INFO] Sent successfully!\n");
        }

        [Test]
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
            await Assert.That(await ReadExactlyStringAsync(survivorStream, 6, source.Token))
                .IsEqualTo("first-");
            await aborting;
            await Task.Delay(500, source.Token);
            gate.SetResult();
            await Assert.That(await ReadExactlyStringAsync(survivorStream, 6, source.Token))
                .IsEqualTo("second");
            var senderBody = await sender;
            await Assert.That(senderBody).Contains("[INFO] A receiver aborted.\n");
            await Assert.That(senderBody).Contains("[INFO] Sent successfully!\n");
            await Assert.That(senderBody.Contains("All receiver(s) was/were received successfully."))
                .IsFalse();
        }

        [Test]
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
            await Assert.That(senderBody).Contains("[INFO] A receiver aborted.\n");
            await Assert.That(senderBody).Contains("[INFO] All receiver(s) was/were aborted halfway.\n");
        }

        [Test]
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
            await Assert.That(slowResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
            // The sender upload must stall: the server may not advance past
            // what the slow receiver has accepted.
            var firstWrite = await Task.WhenAny(
                content.FirstWriteCompleted, Task.Delay(TimeSpan.FromSeconds(2), source.Token));
            await Assert.That(firstWrite)
                .IsNotSameReferenceAs(content.FirstWriteCompleted)
                .Because("Sender upload completed despite the slow receiver not reading.");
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
            await Assert.That(await fast).IsEqualTo((long)firstChunk.Length + 4);
            await Assert.That(await slow).IsEqualTo((long)firstChunk.Length + 4);
            await Assert.That(await sender).Contains("[INFO] Sent successfully!\n");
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

        [Test]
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
                await Assert.That(receiver).IsEqualTo("again");
        }

        [Test]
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
            await Assert.That(receiverResponse.Content.Headers.ContentLength).IsEqualTo(12L);
            await using var stream = await receiverResponse.Content.ReadAsStreamAsync(source.Token);
            await Assert.That(await ReadExactlyStringAsync(stream, 6, source.Token)).IsEqualTo("first-");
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
            await Assert.That(completedCleanly).IsFalse();
            gate.TrySetResult();
            await sender;
        }
    }
}
