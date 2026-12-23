using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static DebugUtils;

namespace PipingServer.Core.Streams.Tests
{
    [TestClass]
    public class PipingStreamTests
    {
        [TestMethod]
        public void WriteTest()
        {
            var Encoding = System.Text.Encoding.UTF8;
            using var Buffer = new MemoryStream();
            using var Stream = new PipingStream(Buffer);
            using var Writer = new StreamWriter(Stream, Encoding, 1024, true);
            var Message = "HELLO WORLD";
            Writer.WriteLine(Message);
            Writer.Dispose();
            Buffer.Seek(0, SeekOrigin.Begin);
            using var Reader = new StreamReader(Buffer, Encoding, false, 1024, true);
            Assert.AreEqual(Message, Reader.ReadLine());
        }

        /// <summary>
        /// The slowest receiver applies backpressure: WriteAsync does not
        /// complete until every receiver has accepted the chunk, so the
        /// body is streamed through instead of buffered as a whole.
        /// </summary>
        [TestMethod, TestCategory("ShortTime")]
        public async Task SlowReceiverAppliesBackpressureAsync()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var fast = new MemoryStream();
            using var slow = new GatedStream(gate.Task);
            using var piping = new PipingStream(fast, slow);
            var write = piping.WriteAsync(new byte[] { 1, 2, 3 }).AsTask();
            try
            {
                var completed = await Task.WhenAny(write, Task.Delay(TimeSpan.FromMilliseconds(200)));
                Assert.AreNotSame(write, completed, "WriteAsync completed before the slow receiver accepted the chunk.");
            }
            finally
            {
                gate.TrySetResult(true);
            }
            await write;
            Assert.AreEqual(3L, fast.Length);
            Assert.AreEqual(3L, slow.Length);
        }
        /// <summary>
        /// FlushAsync also waits for every receiver (regression test: it used
        /// to return without awaiting the receiver flushes).
        /// </summary>
        [TestMethod, TestCategory("ShortTime")]
        public async Task FlushAsyncWaitsForSlowReceiverAsync()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var fast = new MemoryStream();
            using var slow = new GatedStream(gate.Task);
            using var piping = new PipingStream(fast, slow);
            var flush = piping.FlushAsync();
            try
            {
                var completed = await Task.WhenAny(flush, Task.Delay(TimeSpan.FromMilliseconds(200)));
                Assert.AreNotSame(flush, completed, "FlushAsync completed before the slow receiver flushed.");
            }
            finally
            {
                gate.TrySetResult(true);
            }
            await flush;
        }
        sealed class GatedStream : MemoryStream
        {
            readonly Task gate;
            public GatedStream(Task gate) => this.gate = gate;
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, System.Threading.CancellationToken cancellationToken = default)
            {
                await gate.WaitAsync(cancellationToken);
                await base.WriteAsync(buffer, cancellationToken);
            }
            public override async Task FlushAsync(System.Threading.CancellationToken cancellationToken)
            {
                await gate.WaitAsync(cancellationToken);
                await base.FlushAsync(cancellationToken);
            }
        }
        [TestMethod, TestCategory("ShortTime")]
        public void PipingStreamSyncTest()
        {
            var Encoding = new UTF8Encoding(false);
            var Data = Enumerable.Range(0, 5).Select(v => $"number: {v}").ToArray();
            using var TokenSource = CreateTokenSource(TimeSpan.FromMinutes(1));
            using var Buffers = DisposableList.Create(Enumerable.Range(0, 5).Select(v => new PipelineStream()));
            using var Piping = new PipingStream(Buffers);
            var Token = TokenSource.Token;
            using (var writer = new StreamWriter(Piping, Encoding, 1024, true))
            {
                foreach (var Text in Data)
                {
                    Token.ThrowIfCancellationRequested();
                    writer.WriteLine(Text);
                    Trace.WriteLine($"write: {Text}");
                }
            }
            foreach (var (os, index) in Buffers.Select((o, i) => (o, i)))
            {
                using var reader = new StreamReader(os, Encoding, false, 1024, true);
                foreach (var ExpectText in Data)
                {

                    Token.ThrowIfCancellationRequested();
                    var Text = reader.ReadLine();
                    Trace.WriteLine($"cache {index} read: {Text}");
                    Assert.AreEqual(ExpectText, Text);
                }
            }
        }
        static IEnumerable<object[]> PipingStreamAsyncSyncTestData
        {
            get
            {
                yield return new object[]
                {
                    1
                };
                yield return new object[]
                {
                    10
                };
            }
        }
        [TestMethod, TestCategory("ShortTime"), DynamicData(nameof(PipingStreamAsyncSyncTestData))]
        public async Task PipingStreamAsyncSyncTestAsync(int receivers)
        {
            var Encoding = new UTF8Encoding(false);
            var Data = Enumerable.Range(0, 5).Select(v => $"number: {v}\r\n").ToArray();
            using var TokenSource = CreateTokenSource(TimeSpan.FromMinutes(1));
            using var Buffers = DisposableList.Create(Enumerable.Range(0, receivers).Select(v => new PipelineStream()));
            using var Piping = new PipingStream(Buffers);
            var Token = TokenSource.Token;
            foreach (var Text in Data)
            {
                Token.ThrowIfCancellationRequested();
                await Piping.WriteAsync(Encoding.GetBytes(Text).AsMemory(), Token);
                Trace.WriteLine($"write: {Text}");
            }
            var ExpectText = Data.Aggregate("", (v1, v2) => v1 + v2);
            var buffer = new byte[Encoding.GetByteCount(ExpectText)].AsMemory();
            foreach (var (os, index) in Buffers.Select((v, i) => (v, i)))
            {
                var _buffer = buffer;
                Token.ThrowIfCancellationRequested();
                while (_buffer.Length > 0)
                {
                    var count = await os.ReadAsync(_buffer, Token);
                    _buffer = _buffer.Slice(count);
                }
                var Text = Encoding.GetString(buffer.Span);
                Trace.WriteLine($"cache {index} read: {Text}");
                Assert.AreEqual(ExpectText, Text);
            }
        }
        static IEnumerable<object[]> PipingStreamAsyncTestData
        {
            get
            {
                yield return new object[]
                {
                    1
                };
                yield return new object[]
                {
                    10
                };
            }
        }
        [TestMethod, TestCategory("ShortTime"), DynamicData(nameof(PipingStreamAsyncTestData))]
        public async Task PipingStreamAsyncTestAsync(int receivers)
        {
            var Encoding = new UTF8Encoding(false);
            var Data = Enumerable.Range(0, 5).Select(v => $"number: {v}\r\n").ToArray();
            var Time = TimeSpan.FromMinutes(1);
            var Delay = Time / (5 * 2);
            using var TokenSource = CreateTokenSource(Time);
            using var Buffers = DisposableList.Create(Enumerable.Range(0, receivers).Select(v => new PipelineStream()));
            using var Piping = new PipingStream(Buffers);
            var ExpectText = Data.Aggregate(string.Empty, (v1, v2) => v1 + v2);
            var bufferCount = Encoding.GetByteCount(ExpectText);
            var Token = TokenSource.Token;
            var writerTask = Task.Run(async () =>
            {
                foreach (var Text in Data)
                {
                    Token.ThrowIfCancellationRequested();
                    await Piping.WriteAsync(Encoding.GetBytes(Text).AsMemory(), Token);
                    Trace.WriteLine($"write: '{Text.TrimEnd('\r', '\n')}'");
                    await Task.Delay(Delay, Token);
                }
            });
            var cacheReaderTasks =
                Buffers.Select((os, index) =>
                    Task.Run(async () =>
                    {
                        var buffer = new byte[bufferCount].AsMemory();
                        Token.ThrowIfCancellationRequested();
                        var _buffer = buffer;
                        while (_buffer.Length > 0)
                        {
                            var count = await os.ReadAsync(_buffer, Token);
                            Trace.WriteLine($"{index}: {string.Join(' ', _buffer.Slice(0, count).ToArray().Select(v => $"{v:X2}"))}");
                            _buffer = _buffer.Slice(count);
                        }
                        var Text = Encoding.GetString(buffer.Span);
                        Trace.WriteLine($"cache {index} read: {Text}");
                        Assert.AreEqual(ExpectText, Text);
                    }));
            await Task.WhenAll(new[] { writerTask }.Concat(cacheReaderTasks));
        }
    }
}
