using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static PipingServer.Core.Properties.Resources;

namespace PipingServer.Core.Streams
{
    public class PipingStream : Stream
    {
        readonly IDisposable[] Disposables;
        public PipingStream(params Stream[] outputStreams) : this((IEnumerable<Stream>)outputStreams) { }
        public PipingStream(IEnumerable<Stream> outputStreams) : base()
        {
            Disposables = outputStreams.Select(stream =>
            {
                IDisposable? disposable = null;
                PipeWriteByte += ByteWrite;
                PipeWrite += Write;
                PipeWriteAsync += WriteAsync;
                PipeFlush += Flush;
                PipeFlushAsync += FlushAsync;
                disposable = Disposable.Create(() =>
                {
                    PipeWriteByte -= ByteWrite;
                    PipeWrite -= Write;
                    PipeWriteAsync -= WriteAsync;
                    PipeFlush -= Flush;
                    PipeFlushAsync -= FlushAsync;
                });
                return disposable!;
                void ByteWrite(byte value)
                {
                    try
                    {
                        stream.WriteByte(value);
                    }
                    catch (Exception)
                    {
                        disposable?.Dispose();
                    }
                }
                void Write(in ReadOnlySpan<byte> span)
                {
                    try
                    {
                        stream.Write(span);
                    }
                    catch (Exception)
                    {
                        disposable?.Dispose();
                    }
                }
                async ValueTask WriteAsync(ReadOnlyMemory<byte> memory, CancellationToken Token)
                {
                    try
                    {
                        await stream.WriteAsync(memory, Token);
                    }
                    catch (Exception)
                    {
                        disposable?.Dispose();
                    }
                }
                void Flush()
                {
                    try
                    {
                        stream.Flush();
                    }
                    catch (Exception)
                    {
                        disposable?.Dispose();
                    }
                }
                async Task FlushAsync(CancellationToken cancellationToken)
                {
                    try
                    {
                        await stream.FlushAsync(cancellationToken);
                    }
                    catch (Exception)
                    {
                        disposable?.Dispose();
                    }
                }
            }).ToArray();
        }
        #region flush is support
        delegate void PipeFlushEventHandler();
        delegate Task PipeFlushAsyncEventHandler(CancellationToken Token);
        event PipeFlushEventHandler? PipeFlush;
        public override void Flush() => PipeFlush?.Invoke();
        event PipeFlushAsyncEventHandler? PipeFlushAsync;
        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            // Capture once: a receiver disconnecting on another thread may
            // unsubscribe between a null check and GetInvocationList().
            var handlers = PipeFlushAsync;
            if (handlers is null)
                return;
            var Tasks = new List<Task>();
            List<Exception>? errors = null;
            foreach (var handler in handlers.GetInvocationList().OfType<PipeFlushAsyncEventHandler>())
            {
                try
                {
                    Tasks.Add(handler.Invoke(cancellationToken));
                }
                catch (Exception e)
                {
                    // Keep invoking/awaiting the rest so no started flush is
                    // left unobserved.
                    (errors ??= new List<Exception>()).Add(e);
                }
            }
            await Task.WhenAll(Tasks);
            if (errors is not null)
                throw new AggregateException(errors);
        }
        #endregion
        #region seek is not support
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin origin)
            => throw new InvalidOperationException(string.Format(CannotSeekIn, nameof(PipingStream)));
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }
        #endregion
        #region length is not support
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Length => throw new NotSupportedException();
        #endregion
        #region read is not support
        public override bool CanRead => false;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan().Slice(offset, count));
        public override int Read(Span<byte> buffer) => throw new NotSupportedException();
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => await ReadAsync(buffer.AsMemory().Slice(offset, count), cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override int ReadByte() => throw new NotSupportedException();
        #endregion
        #region write is support
        delegate ValueTask PipeWriteAsyncEventHandler(ReadOnlyMemory<byte> memory, CancellationToken Token);
        delegate void PipeWriteEventHandler(in ReadOnlySpan<byte> span);
        delegate void PipeWriteByteEventHandler(byte value);
        public override bool CanWrite => true;
        event PipeWriteEventHandler? PipeWrite;
        event PipeWriteByteEventHandler? PipeWriteByte;
        public override void Write(ReadOnlySpan<byte> buffer) => PipeWrite?.Invoke(buffer);
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan().Slice(offset, count));

        event PipeWriteAsyncEventHandler? PipeWriteAsync;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Capture once: a receiver disconnecting on another thread may
            // unsubscribe between a null check and GetInvocationList().
            var handlers = PipeWriteAsync;
            if (handlers is null)
                return;
            // Await every receiver: the slowest receiver applies backpressure to the sender,
            // so the body is streamed through instead of being buffered as a whole.
            var Tasks = new List<Task>();
            List<Exception>? errors = null;
            foreach (var handler in handlers.GetInvocationList().OfType<PipeWriteAsyncEventHandler>())
            {
                try
                {
                    Tasks.Add(handler.Invoke(buffer, cancellationToken).AsTask());
                }
                catch (Exception e)
                {
                    // Keep invoking/awaiting the rest: returning early would
                    // let the caller reuse the buffer while a started write
                    // is still reading it.
                    (errors ??= new List<Exception>()).Add(e);
                }
            }
            await Task.WhenAll(Tasks);
            if (errors is not null)
                throw new AggregateException(errors);
        }
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => await WriteAsync(buffer.AsMemory().Slice(offset, count), cancellationToken);
        public override void WriteByte(byte value) => PipeWriteByte?.Invoke(value);
        #endregion
        #region copy to is not support
        public override void CopyTo(Stream destination, int bufferSize) => throw new NotSupportedException();
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => throw new NotSupportedException();
        #endregion
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            // event clear
            foreach (var disposable in Disposables)
                disposable.Dispose();
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            // event clear
            foreach (var disposable in Disposables)
                disposable.Dispose();
        }
        internal class Disposable : IDisposable
        {
            Action? Action;
            Disposable(Action Action) => this.Action = Action;
            public static IDisposable Create(Action Action) => new Disposable(Action ?? throw new ArgumentNullException(nameof(Action)));

            #region IDisposable Support
            private bool disposedValue = false; // 重複する呼び出しを検出するには

            protected virtual void Dispose(bool disposing)
            {
                if (!disposedValue)
                {
                    if (disposing)
                    {
                        try
                        {
                            Action?.Invoke();
                        }
                        catch { }
                        Action = null;
                    }
                    disposedValue = true;
                }
            }

            ~Disposable()
            {
                Dispose(false);
            }

            void IDisposable.Dispose()
            {
                Dispose(true);
                GC.SuppressFinalize(this);
            }
            #endregion

        }
    }
}
