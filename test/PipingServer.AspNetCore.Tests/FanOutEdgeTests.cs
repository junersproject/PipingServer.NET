using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PipingServer.AspNetCore.Internal;

namespace PipingServer.AspNetCore.Tests
{
    [TestClass]
    public class FanOutEdgeTests
    {
        sealed class StubPipeWriter : PipeWriter
        {
            readonly byte[] buffer = new byte[8192];
            public Func<CancellationToken, ValueTask<FlushResult>>? OnFlush { get; set; }
            public bool ThrowOnWrite { get; set; }
            public int Written { get; private set; }

            public override void Advance(int bytes) => Written += bytes;
            public override Memory<byte> GetMemory(int sizeHint = 0) => buffer;
            public override Span<byte> GetSpan(int sizeHint = 0)
                => ThrowOnWrite ? throw new InvalidOperationException("writer gone") : buffer;
            public override void CancelPendingFlush() { }
            public override void Complete(Exception? exception = null) { }
            public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
                => OnFlush?.Invoke(cancellationToken)
                   ?? ValueTask.FromResult(new FlushResult(false, false));
        }

        sealed class StubPipeReader : PipeReader
        {
            readonly Func<ReadResult> read;
            public StubPipeReader(Func<ReadResult> read) => this.read = read;
            public override void AdvanceTo(SequencePosition consumed) { }
            public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
            public override void CancelPendingRead() { }
            public override void Complete(Exception? exception = null) { }
            public override bool TryRead(out ReadResult result)
            {
                result = read();
                return true;
            }
            public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
                => ValueTask.FromResult(read());
        }

        static FanOutReceiver Receiver(PipeWriter writer, CancellationToken token = default)
            => new(writer, token);

        [TestMethod]
        public void TryCancelDisposedSource()
        {
            PipeFanOut.TryCancel(null);
            var source = new CancellationTokenSource();
            source.Dispose();
            PipeFanOut.TryCancel(source);
            using var live = new CancellationTokenSource();
            PipeFanOut.TryCancel(live);
            Assert.IsTrue(live.IsCancellationRequested);
        }

        [TestMethod]
        public async Task AllReceiversAbortedBeforeStartAsync()
        {
            using var abort = new CancellationTokenSource();
            abort.Cancel();
            var notified = 0;
            var outcome = await PipeFanOut.RunAsync(
                new Pipe().Reader,
                new[] { Receiver(new StubPipeWriter(), abort.Token) },
                CancellationToken.None,
                _ => { notified++; return Task.CompletedTask; });
            Assert.AreEqual(FanOutOutcome.AllReceiversAborted, outcome);
            Assert.AreEqual(1, notified);
        }

        [TestMethod]
        public async Task ReceiverAbortingDuringNotificationCancelsReadAsync()
        {
            // First receiver is already aborted; notifying about it aborts
            // the second. The fan-out must notice before blocking on a
            // stalled sender read, drop the second, and end.
            using var abort1 = new CancellationTokenSource();
            using var abort2 = new CancellationTokenSource();
            abort1.Cancel();
            var notified = 0;
            var outcome = await PipeFanOut.RunAsync(
                new Pipe().Reader,
                new[]
                {
                    Receiver(new StubPipeWriter(), abort1.Token),
                    Receiver(new StubPipeWriter(), abort2.Token),
                },
                CancellationToken.None,
                _ =>
                {
                    notified++;
                    abort2.Cancel();
                    return Task.CompletedTask;
                }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(FanOutOutcome.AllReceiversAborted, outcome);
            Assert.AreEqual(2, notified);
        }

        [TestMethod]
        public async Task ReceiverAbortsWhileSenderStalledAsync()
        {
            var senderPipe = new Pipe();
            var goodPipe = new Pipe();
            using var abort = new CancellationTokenSource();
            var notified = 0;
            var fanOut = PipeFanOut.RunAsync(
                senderPipe.Reader,
                new[]
                {
                    Receiver(new StubPipeWriter(), abort.Token),
                    Receiver(goodPipe.Writer),
                },
                CancellationToken.None,
                _ => { notified++; return Task.CompletedTask; });
            await Task.Delay(200);
            abort.Cancel();
            await senderPipe.Writer.WriteAsync(new byte[] { 1, 2, 3 });
            await senderPipe.Writer.CompleteAsync();
            Assert.AreEqual(FanOutOutcome.Completed,
                await fanOut.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.AreEqual(1, notified);
            var read = await goodPipe.Reader.ReadAsync();
            Assert.AreEqual(3, read.Buffer.Length);
            goodPipe.Reader.AdvanceTo(read.Buffer.End);
        }

        [TestMethod]
        public async Task CancelPendingReadResumesAsync()
        {
            var senderPipe = new Pipe();
            var goodPipe = new Pipe();
            var fanOut = PipeFanOut.RunAsync(
                senderPipe.Reader,
                new[] { Receiver(goodPipe.Writer) },
                CancellationToken.None,
                _ => Task.CompletedTask);
            await Task.Delay(200);
            senderPipe.Reader.CancelPendingRead();
            await senderPipe.Writer.WriteAsync(new byte[] { 9 });
            await senderPipe.Writer.CompleteAsync();
            Assert.AreEqual(FanOutOutcome.Completed,
                await fanOut.WaitAsync(TimeSpan.FromSeconds(10)));
            var read = await goodPipe.Reader.ReadAsync();
            Assert.AreEqual(1, read.Buffer.Length);
            goodPipe.Reader.AdvanceTo(read.Buffer.End);
        }

        [TestMethod]
        public async Task WriterFailuresDropReceiverAsync()
        {
            foreach (var writer in new[]
            {
                new StubPipeWriter { ThrowOnWrite = true },
                new StubPipeWriter
                {
                    OnFlush = _ => ValueTask.FromResult(new FlushResult(true, false)),
                },
                new StubPipeWriter
                {
                    OnFlush = _ => ValueTask.FromResult(new FlushResult(false, true)),
                },
                new StubPipeWriter
                {
                    OnFlush = _ => throw new InvalidOperationException("flush gone"),
                },
            })
            {
                var senderPipe = new Pipe();
                var notified = 0;
                var fanOut = PipeFanOut.RunAsync(
                    senderPipe.Reader,
                    new[] { Receiver(writer) },
                    CancellationToken.None,
                    _ => { notified++; return Task.CompletedTask; });
                await senderPipe.Writer.WriteAsync(new byte[] { 1 });
                Assert.AreEqual(FanOutOutcome.AllReceiversAborted,
                    await fanOut.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.AreEqual(1, notified);
                await senderPipe.Writer.CompleteAsync();
            }
        }

        [TestMethod]
        public async Task SenderAbortDuringFlushThrowsAsync()
        {
            using var senderAbort = new CancellationTokenSource();
            var writer = new StubPipeWriter
            {
                OnFlush = _ =>
                {
                    senderAbort.Cancel();
                    return ValueTask.FromResult(new FlushResult(false, false));
                },
            };
            var senderPipe = new Pipe();
            var fanOut = PipeFanOut.RunAsync(
                senderPipe.Reader,
                new[] { Receiver(writer) },
                senderAbort.Token,
                _ => Task.CompletedTask);
            await senderPipe.Writer.WriteAsync(new byte[] { 1 });
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                async () => await fanOut.WaitAsync(TimeSpan.FromSeconds(10)));
            await senderPipe.Writer.CompleteAsync();
        }

        [TestMethod]
        public async Task CanceledReadWithSenderAbortedThrowsAsync()
        {
            using var senderAbort = new CancellationTokenSource();
            senderAbort.Cancel();
            var reader = new StubPipeReader(
                () => new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: true, isCompleted: false));
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
                await PipeFanOut.RunAsync(
                    reader,
                    new[] { Receiver(new StubPipeWriter()) },
                    senderAbort.Token,
                    _ => Task.CompletedTask));
        }
    }
}
