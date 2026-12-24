using System;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PipingServer.AspNetCore.Internal;

namespace PipingServer.AspNetCore.Tests
{
    public class HandlerEdgeTests
    {
        sealed class StubWriter : PipeWriter
        {
            readonly byte[] buffer = new byte[8192];
            public Func<CancellationToken, ValueTask<FlushResult>>? OnFlush { get; set; }
            public bool ThrowOnComplete { get; set; }
            public MemoryStream Sink { get; } = new();
            public override void Advance(int bytes) => Sink.Write(buffer, 0, bytes);
            public override Memory<byte> GetMemory(int sizeHint = 0) => buffer;
            public override Span<byte> GetSpan(int sizeHint = 0) => buffer;
            public override void CancelPendingFlush() { }
            public override void Complete(Exception? exception = null)
            {
                if (ThrowOnComplete)
                    throw new InvalidOperationException("complete failed");
            }
            public override ValueTask CompleteAsync(Exception? exception = null)
            {
                Complete(exception);
                return ValueTask.CompletedTask;
            }
            public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
                => OnFlush?.Invoke(cancellationToken)
                   ?? ValueTask.FromResult(new FlushResult(false, false));
        }

        sealed class BodyFeature : IHttpResponseBodyFeature
        {
            public BodyFeature(PipeWriter writer) => Writer = writer;
            public PipeWriter Writer { get; }
            public Stream Stream => throw new NotSupportedException();
            public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task SendFileAsync(string path, long offset, long? count,
                CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task CompleteAsync() => Task.CompletedTask;
            public void DisableBuffering() { }
        }

        sealed class LifetimeFeature : IHttpRequestLifetimeFeature
        {
            public LifetimeFeature(CancellationToken token) => RequestAborted = token;
            public CancellationToken RequestAborted { get; set; }
            public bool Aborted { get; private set; }
            public bool ThrowOnAbort { get; set; }
            public void Abort()
            {
                Aborted = true;
                if (ThrowOnAbort)
                    throw new InvalidOperationException("abort failed");
            }
        }

        sealed class StartedResponseFeature : IHttpResponseFeature
        {
            public int StatusCode { get; set; } = 200;
            public string? ReasonPhrase { get; set; }
            public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
            public Stream Body { get; set; } = new MemoryStream();
            public bool HasStarted => true;
            public void OnStarting(Func<object, Task> callback, object state) { }
            public void OnCompleted(Func<object, Task> callback, object state) { }
        }

        sealed class SocketFeature : IConnectionSocketFeature
        {
            public SocketFeature(Socket socket) => Socket = socket;
            public Socket Socket { get; }
        }

        sealed class GatedStream : Stream
        {
            readonly Task gate;
            public GatedStream(Task gate) => this.gate = gate;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await gate.WaitAsync(cancellationToken);
                return 0;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count)
                => throw new NotSupportedException();
        }

        static PipingServerHandler Handler(RendezvousStore store, PipingServerOptions? options = null)
            => new(store, Options.Create(options ?? new PipingServerOptions()),
                NullLogger<PipingServerHandler>.Instance);

        static DefaultHttpContext Context(
            string method, string path, CancellationToken token = default)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.RouteValues["path"] = path.TrimStart('/');
            context.RequestAborted = token;
            context.Response.Body = new MemoryStream();
            return context;
        }

        static string Body(DefaultHttpContext context)
        {
            context.Response.Body.Position = 0;
            return new StreamReader(context.Response.Body).ReadToEnd();
        }

        [Test]
        public async Task ErrorAfterResponseStartedIsSuppressedAsync()
        {
            var handler = Handler(new RendezvousStore());
            var context = Context("DELETE", "/x");
            context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
            await handler.HandleAsync(context, string.Empty);
            // Allow header is set before the error write, but the started
            // response status/body must not be rewritten.
            await Assert.That(context.Response.StatusCode).IsEqualTo(200);
            await Assert.That(Body(context)).IsEqualTo(string.Empty);
        }

        [Test]
        public async Task AnnounceTimeoutRejectsReceiverAsync()
        {
            var store = new RendezvousStore();
            var senderContext = Context("PUT", "/x");
            var sender = store.RegisterSender("\n/x", "/x", 2, senderContext);
            await Assert.That(sender.Error).IsNull();
            var handler = Handler(store,
                new PipingServerOptions { WaitingTimeout = TimeSpan.FromMilliseconds(200) });
            var receiverContext = Context("GET", "/x");
            receiverContext.Request.QueryString = new QueryString("?n=2");
            await handler.HandleAsync(receiverContext, string.Empty)
                .WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(receiverContext.Response.StatusCode).IsEqualTo(400);
            await Assert.That(Body(receiverContext)).IsEqualTo("[ERROR] Waiting for a sender timed out.\n");
            // The receiver slot was freed: another receiver may wait.
            var again = store.RegisterReceiver("\n/x", "/x", 2, Context("GET", "/x"));
            await Assert.That(again.Error).IsNull();
        }

        [Test]
        public async Task AnnounceAbortFreesReceiverAsync()
        {
            var store = new RendezvousStore();
            store.RegisterSender("\n/x", "/x", 2, Context("PUT", "/x"));
            var handler = Handler(store);
            using var abort = new CancellationTokenSource();
            var receiverContext = Context("GET", "/x", abort.Token);
            receiverContext.Request.QueryString = new QueryString("?n=2");
            var handling = handler.HandleAsync(receiverContext, string.Empty);
            await Task.Delay(200);
            abort.Cancel();
            await handling.WaitAsync(TimeSpan.FromSeconds(10));
            var again = store.RegisterReceiver("\n/x", "/x", 2, Context("GET", "/x"));
            await Assert.That(again.Error).IsNull();
        }

        [Test]
        public async Task ReceiverHeadersErrorAndAbortAsync()
        {
            foreach (var outcome in new[]
            {
                HeadersOutcome.Error("[ERROR] Failed to parse multipart/form-data.\n"),
                HeadersOutcome.Abort,
            })
            {
                var store = new RendezvousStore();
                var sender = store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x"));
                sender.Slot!.WaitingMessageWritten.TrySetResult();
                var handler = Handler(store);
                var lifetime = new LifetimeFeature(CancellationToken.None);
                var receiverContext = Context("GET", "/x");
                receiverContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
                var handling = handler.HandleAsync(receiverContext, string.Empty);
                var pipe = await sender.Slot!.Established.Task.WaitAsync(TimeSpan.FromSeconds(10));
                pipe.HeadersReady.TrySetResult(outcome);
                // Transfer cleanup normally releases the receiver.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200);
                    pipe.Receivers[0].Completion.TrySetResult();
                });
                await handling.WaitAsync(TimeSpan.FromSeconds(10));
                if (outcome.ErrorMessage is not null)
                {
                    await Assert.That(receiverContext.Response.StatusCode).IsEqualTo(400);
                    await Assert.That(Body(receiverContext)).IsEqualTo(outcome.ErrorMessage);
                }
                else
                {
                    await Assert.That(lifetime.Aborted).IsTrue();
                }
            }
        }

        [Test]
        public async Task ReceiverAbortsWhileWaitingForHeadersAsync()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x"));
            sender.Slot!.WaitingMessageWritten.TrySetResult();
            var handler = Handler(store);
            using var abort = new CancellationTokenSource();
            var receiverContext = Context("GET", "/x", abort.Token);
            var handling = handler.HandleAsync(receiverContext, string.Empty);
            var pipe = await sender.Slot!.Established.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(200);
            abort.Cancel();
            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
                pipe.Receivers[0].Completion.TrySetResult();
            });
            await handling.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(await pipe.Receivers[0].Ready.Task).IsFalse();
        }

        [Test]
        public async Task WriteReceiverHeadersFlushThrowsAsync()
        {
            var store = new RendezvousStore();
            var senderContext = Context("PUT", "/x");
            senderContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
            senderContext.Request.ContentLength = 5;
            var handler = Handler(store);
            var senderTask = handler.HandleAsync(senderContext, string.Empty);
            await Task.Delay(200);
            var receiverContext = Context("GET", "/x");
            var writer = new StubWriter
            {
                OnFlush = _ => throw new InvalidOperationException("flush failed"),
            };
            receiverContext.Features.Set<IHttpResponseBodyFeature>(new BodyFeature(writer));
            var lifetime = new LifetimeFeature(CancellationToken.None) { ThrowOnAbort = true };
            receiverContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            var receiverTask = handler.HandleAsync(receiverContext, string.Empty);
            await Task.WhenAll(senderTask, receiverTask).WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(lifetime.Aborted).IsTrue();
            await Assert.That(Body(senderContext)).Contains("[INFO] A receiver aborted.\n");
            await Assert.That(Body(senderContext)).Contains("All receiver(s) was/were aborted halfway.");
        }

        [Test]
        public async Task MultipartNoSectionIsErrorAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var content = new ByteArrayContent(Encoding.ASCII.GetBytes("--boundary--\r\n"));
            content.Headers.ContentType =
                System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=boundary");
            var (sender, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/multipart-empty", content, source.Token)
                .ContinueWith(t => t.IsFaulted
                    ? throw t.Exception!.InnerException!
                    : t.Result, source.Token);
            using (receiverResponse)
            {
                await Assert.That(receiverResponse.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(receiver).IsEqualTo("[ERROR] Failed to parse multipart/form-data.\n");
                await Assert.That(sender).Contains("[ERROR] Failed to send.\n");
            }
        }

        [Test]
        public async Task MultipartPartContentLengthForwardedAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var body = "--boundary\r\n" +
                "Content-Disposition: form-data; name=\"input_file\"; filename=\"a.txt\"\r\n" +
                "Content-Type: text/plain\r\n" +
                "Content-Length: 5\r\n" +
                "\r\nhello\r\n--boundary--\r\n";
            var content = new ByteArrayContent(Encoding.ASCII.GetBytes(body));
            content.Headers.ContentType =
                System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=boundary");
            var (_, receiverResponse, receiver) = await TestUtil.TransferAsync(
                app.Client, "/multipart-length", content, source.Token);
            using (receiverResponse)
            {
                await Assert.That(receiver).IsEqualTo("hello");
                await Assert.That(receiverResponse.Content.Headers.ContentLength).IsEqualTo(5L);
            }
        }

        [Test]
        public async Task MultipartMalformedSectionIsErrorAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var body = "--boundary\r\nBadHeaderWithoutColon\r\n\r\nhello\r\n--boundary--\r\n";
            var content = new ByteArrayContent(Encoding.ASCII.GetBytes(body));
            content.Headers.ContentType =
                System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=boundary");
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/multipart-bad");
                request.Content = content;
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            using var receiverResponse = await app.Client.GetAsync(
                "/multipart-bad", HttpCompletionOption.ResponseHeadersRead, source.Token);
            var receiver = await TestUtil.ReadStringAsync(receiverResponse, source.Token);
            if (receiverResponse.StatusCode == HttpStatusCode.BadRequest)
            {
                await Assert.That(receiver).IsEqualTo("[ERROR] Failed to parse multipart/form-data.\n");
                await Assert.That(await sender).Contains("[ERROR] Failed to send.\n");
            }
            else
            {
                // MultipartReader may tolerate the malformed header line;
                // then the part body must still arrive intact.
                await Assert.That(receiver).IsEqualTo("hello");
                await sender;
            }
        }

        [Test]
        public async Task AllReceiversAbortDuringMultipartPrepareAsync()
        {
            var store = new RendezvousStore();
            var handler = Handler(store);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var senderContext = Context("POST", "/x");
            senderContext.Request.Headers.ContentType = "multipart/form-data; boundary=boundary";
            senderContext.Request.Body = new GatedStream(gate.Task);
            var senderTask = handler.HandleAsync(senderContext, string.Empty);
            await Task.Delay(200);
            using var abort = new CancellationTokenSource();
            var receiverContext = Context("GET", "/x", abort.Token);
            var receiverTask = handler.HandleAsync(receiverContext, string.Empty);
            await Task.Delay(300);
            abort.Cancel();
            await Task.WhenAll(senderTask, receiverTask).WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(Body(senderContext))
                .Contains("[INFO] All receiver(s) was/were aborted halfway.\n");
            gate.TrySetResult();
        }

        [Test]
        public async Task SenderBodyFailureDropsReceiversAsync()
        {
            var store = new RendezvousStore();
            var handler = Handler(store);
            var senderContext = Context("PUT", "/x");
            senderContext.Request.Body = new ThrowingStream();
            senderContext.Request.ContentLength = 5;
            var senderTask = handler.HandleAsync(senderContext, string.Empty);
            await Task.Delay(200);
            var receiverContext = Context("GET", "/x");
            var lifetime = new LifetimeFeature(CancellationToken.None) { ThrowOnAbort = true };
            receiverContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            var receiverTask = handler.HandleAsync(receiverContext, string.Empty);
            await Task.WhenAll(senderTask, receiverTask).WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(lifetime.Aborted).IsTrue();
            await Assert.That(Body(senderContext)).Contains("[ERROR] Failed to send.\n");
        }

        sealed class ThrowingStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
                => throw new IOException("body failed");
            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer, CancellationToken cancellationToken = default)
                => throw new IOException("body failed");
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count)
                => throw new NotSupportedException();
        }

        [Test]
        public async Task SenderAbortRacingEstablishmentRunsCleanupAsync()
        {
            var store = new RendezvousStore();
            var handler = Handler(store);
            using var abort = new CancellationTokenSource();
            var senderContext = Context("PUT", "/x", abort.Token);
            senderContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
            senderContext.Request.ContentLength = 5;
            var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = new StubWriter
            {
                OnFlush = async token =>
                {
                    await flushGate.Task.WaitAsync(token);
                    return new FlushResult(false, false);
                },
            };
            senderContext.Features.Set<IHttpResponseBodyFeature>(new BodyFeature(writer));
            var senderTask = handler.HandleAsync(senderContext, string.Empty);
            await Task.Delay(200);
            // Receiver establishes while the sender is still writing its
            // waiting message; then the sender disconnects.
            var receiver = store.RegisterReceiver("\n/x", "/x", 1, Context("GET", "/x"));
            await Assert.That(receiver.Established).IsNotNull();
            receiver.Established!.Sender.CompletePendingReceiverInfo();
            abort.Cancel();
            flushGate.SetResult();
            await senderTask.WaitAsync(TimeSpan.FromSeconds(10));
            // Cleanup ran: receiver completion released and path reusable.
            await (await receiver.Slot!.Established.Task).Receivers[0].Completion.Task
                .WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x")).Error).IsNull();
        }

        [Test]
        public async Task MonitorDisconnectAbortsContextAsync()
        {
            var store = new RendezvousStore();
            var handler = Handler(store);
            using var abort = new CancellationTokenSource();
            var senderContext = Context("PUT", "/x", abort.Token);
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Dispose();
            senderContext.Features.Set<IConnectionSocketFeature>(new SocketFeature(socket));
            var lifetime = new LifetimeFeature(abort.Token);
            senderContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            var senderTask = handler.HandleAsync(senderContext, string.Empty);
            // Monitor polls the disposed socket, treats it as closed, and
            // aborts the context; then cancel to let the handler return.
            await Task.Delay(600);
            abort.Cancel();
            await senderTask.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(lifetime.Aborted).IsTrue();
        }

        [Test]
        public async Task ReceiverCompleteFailureCountsAsAbortedAsync()
        {
            var store = new RendezvousStore();
            var handler = Handler(store);
            var senderContext = Context("PUT", "/x");
            senderContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
            senderContext.Request.ContentLength = 5;
            var senderTask = handler.HandleAsync(senderContext, string.Empty);
            await Task.Delay(200);
            var receiverContext = Context("GET", "/x");
            var writer = new StubWriter { ThrowOnComplete = true };
            receiverContext.Features.Set<IHttpResponseBodyFeature>(new BodyFeature(writer));
            var receiverTask = handler.HandleAsync(receiverContext, string.Empty);
            await Task.WhenAll(senderTask, receiverTask).WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(Encoding.UTF8.GetString(writer.Sink.ToArray())).IsEqualTo("hello");
            await Assert.That(Body(senderContext)).Contains("[INFO] A receiver aborted.\n");
            await Assert.That(Body(senderContext)).Contains("[INFO] Sent successfully!\n");
            await Assert.That(Body(senderContext).Contains(
                "All receiver(s) was/were received successfully.", StringComparison.Ordinal)).IsFalse();
        }

        [Test]
        public async Task PrepareBodyInvalidBoundaryAsync()
        {
            var handler = Handler(new RendezvousStore());
            var context = Context("POST", "/x");
            context.Request.Headers.ContentType = "multipart/form-data";
            context.Request.Body = new MemoryStream(Encoding.ASCII.GetBytes("not multipart"));
            var prepared = await handler.PrepareBodyAsync(context, CancellationToken.None);
            await Assert.That(prepared.Error).IsEqualTo("[ERROR] Failed to parse multipart/form-data.\n");
            await Assert.That(prepared.Reader).IsNull();
        }

        [Test]
        public async Task ReceiverAnnounceFaultAfterEstablishmentAsync()
        {
            // Defensive race: the announce faults with cancellation after
            // establishment; the receiver must stay until transfer
            // completion releases it instead of returning early.
            var store = new RendezvousStore();
            var sender = store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x"));
            sender.Slot!.WaitingMessageWritten.TrySetException(
                new OperationCanceledException());
            var handler = Handler(store);
            using var abort = new CancellationTokenSource();
            abort.Cancel();
            var receiverContext = Context("GET", "/x", abort.Token);
            var handling = handler.HandleAsync(receiverContext, string.Empty);
            var pipe = await sender.Slot.Established.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                pipe.Receivers[0].Completion.TrySetResult();
            });
            await handling.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(await pipe.Receivers[0].Ready.Task).IsFalse();
        }

        [Test]
        public async Task AnnounceTimeoutAfterEstablishmentStillServesReceiverAsync()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x"));
            var handler = Handler(store,
                new PipingServerOptions { WaitingTimeout = TimeSpan.FromMilliseconds(200) });
            var receiverContext = Context("GET", "/x");
            var handling = handler.HandleAsync(receiverContext, string.Empty);
            var pipe = await sender.Slot!.Established.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(400);
            pipe.HeadersReady.TrySetResult(HeadersOutcome.Success(
                new ReceiverHeaders(null, 0, null, Microsoft.Extensions.Primitives.StringValues.Empty)));
            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
                pipe.Receivers[0].Completion.TrySetResult();
            });
            await handling.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(receiverContext.Response.StatusCode).IsEqualTo(200);
            await Assert.That(await pipe.Receivers[0].Ready.Task).IsTrue();
        }

        [Test]
        public async Task WaitForPipeAbortRacingEstablishmentAsync()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x"));
            var receiver = store.RegisterReceiver("\n/x", "/x", 1, Context("GET", "/x"));
            var handler = Handler(store);
            using var abort = new CancellationTokenSource();
            abort.Cancel();
            var context = Context("GET", "/x", abort.Token);
            var pipe = await handler.WaitForPipeAsync(context, "\n/x", receiver.Slot!);
            await Assert.That(pipe).IsSameReferenceAs(receiver.Established);
            await Assert.That(sender.Slot).IsNotNull();
        }

        [Test]
        public async Task HandleReceiverCancellationRacedAsync()
        {
            var store = new RendezvousStore();
            store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x"));
            var receiver = store.RegisterReceiver("\n/x", "/x", 1, Context("GET", "/x"));
            var handler = Handler(store);
            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
                receiver.Established!.Receivers[0].Completion.TrySetResult();
            });
            await handler.HandleReceiverCancellationAsync("\n/x", receiver.Slot!, null)
                .WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(await receiver.Slot!.Ready.Task).IsFalse();
            // With the pipe already known, cancellation handling is a no-op
            // (the transfer cleanup releases the receiver).
            await handler.HandleReceiverCancellationAsync(
                "\n/x", receiver.Slot!, receiver.Established);
        }

        [Test]
        public async Task SenderExceptionAfterEstablishmentRunsCleanupAsync()
        {
            // Fault injection: a negative WaitingTimeout makes the wait
            // throw after establishment; transfer cleanup must still run
            // and deliver the body instead of leaking the path.
            var store = new RendezvousStore();
            var receiverContext = Context("GET", "/x");
            var receiver = store.RegisterReceiver("\n/x", "/x", 1, receiverContext);
            receiver.Slot!.Ready.TrySetResult(true);
            var handler = Handler(store,
                new PipingServerOptions { WaitingTimeout = TimeSpan.FromSeconds(-2) });
            var senderContext = Context("PUT", "/x");
            senderContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
            senderContext.Request.ContentLength = 5;
            await handler.HandleAsync(senderContext, string.Empty)
                .WaitAsync(TimeSpan.FromSeconds(10));
            await (await receiver.Slot!.Established.Task).Receivers[0].Completion.Task
                .WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(Body(receiverContext)).IsEqualTo("hello");
            await Assert.That(Body(senderContext)).Contains("[INFO] Sent successfully!\n");
            await Assert.That(store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x")).Error).IsNull();
        }

        [Test]
        public async Task ReceiverErrorWriteCanceledAsync()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("\n/x", "/x", 1, Context("PUT", "/x"));
            sender.Slot!.WaitingMessageWritten.TrySetResult();
            var handler = Handler(store);
            using var abort = new CancellationTokenSource();
            var receiverContext = Context("GET", "/x", abort.Token);
            var writer = new StubWriter
            {
                OnFlush = _ =>
                {
                    abort.Cancel();
                    throw new OperationCanceledException(abort.Token);
                },
            };
            receiverContext.Features.Set<IHttpResponseBodyFeature>(new BodyFeature(writer));
            var handling = handler.HandleAsync(receiverContext, string.Empty);
            var pipe = await sender.Slot.Established.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pipe.HeadersReady.TrySetResult(HeadersOutcome.Error("[ERROR] boom.\n"));
            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
                pipe.Receivers[0].Completion.TrySetResult();
            });
            await handling.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Test]
        public async Task MonitorCancelWhilePollingAsync()
        {
            var store = new RendezvousStore();
            var handler = Handler(store);
            var senderContext = Context("PUT", "/x");
            senderContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
            senderContext.Request.ContentLength = 5;
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            senderContext.Features.Set<IConnectionSocketFeature>(new SocketFeature(udp));
            var senderTask = handler.HandleAsync(senderContext, string.Empty);
            await Task.Delay(200);
            var receiverContext = Context("GET", "/x");
            var receiverTask = handler.HandleAsync(receiverContext, string.Empty);
            await Task.WhenAll(senderTask, receiverTask).WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(Body(receiverContext)).IsEqualTo("hello");
        }

        [Test]
        public async Task MonitorExitsWhenRequestAbortedAsync()
        {
            var handler = Handler(new RendezvousStore());
            using var abort = new CancellationTokenSource();
            var context = Context("PUT", "/x", abort.Token);
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            context.Features.Set<IConnectionSocketFeature>(new SocketFeature(udp));
            var monitor = handler.MonitorDisconnectAsync(context, CancellationToken.None);
            await Task.Delay(300);
            abort.Cancel();
            await monitor.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Test]
        public async Task AllReceiversAbortMidTransferAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/abort-mid");
                request.Content = new GatedContent("first-", "second", gate.Task);
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            using var receiverAbort = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var receiver = Task.Run(async () =>
            {
                try
                {
                    using var response = await app.Client.GetAsync(
                        "/abort-mid", HttpCompletionOption.ResponseHeadersRead, receiverAbort.Token);
                    await using var stream = await response.Content.ReadAsStreamAsync(receiverAbort.Token);
                    var buffer = new byte[6];
                    await stream.ReadExactlyAsync(buffer, receiverAbort.Token);
                    return Encoding.UTF8.GetString(buffer);
                }
                catch (Exception e) when (e is OperationCanceledException or HttpRequestException)
                {
                    return null;
                }
            }, source.Token);
            await Assert.That(await receiver.WaitAsync(source.Token)).IsEqualTo("first-");
            receiverAbort.Cancel();
            await Task.Delay(300, source.Token);
            gate.SetResult();
            var senderBody = await sender;
            await Assert.That(senderBody).Contains("[INFO] A receiver aborted.\n");
            await Assert.That(senderBody).Contains("All receiver(s) was/were aborted halfway.");
        }
    }
}
