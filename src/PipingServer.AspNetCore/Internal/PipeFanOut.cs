using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace PipingServer.AspNetCore.Internal
{
    internal enum FanOutOutcome
    {
        Completed,
        AllReceiversAborted,
    }

    internal sealed class FanOutReceiver
    {
        int abortedNotified;

        public FanOutReceiver(PipeWriter writer, CancellationToken aborted, object? tag = null)
        {
            Writer = writer;
            Aborted = aborted;
            Tag = tag;
        }

        public PipeWriter Writer { get; }
        public CancellationToken Aborted { get; }
        public object? Tag { get; }
        public bool TryMarkAbortedNotified() => Interlocked.Exchange(ref abortedNotified, 1) == 0;
    }

    /// <summary>
    /// Streams a sender <see cref="PipeReader"/> to every receiver
    /// <see cref="PipeWriter"/>. The reader is only advanced after every
    /// active receiver flushed the chunk, so the slowest receiver applies
    /// backpressure and the body is never buffered as a whole or stored.
    /// A receiver that fails or disconnects is dropped (even while the
    /// sender is stalled); the rest continue.
    /// </summary>
    internal static class PipeFanOut
    {
        public static async Task<FanOutOutcome> RunAsync(
            PipeReader reader,
            IReadOnlyList<FanOutReceiver> receivers,
            CancellationToken senderAborted,
            Func<FanOutReceiver, Task> onReceiverAborted)
        {
            var active = new List<FanOutReceiver>(receivers);
            CancellationTokenSource? currentRead = null;
            var registrations = new List<CancellationTokenRegistration>();
            foreach (var receiver in receivers)
            {
                registrations.Add(receiver.Aborted.Register(() =>
                {
                    try
                    {
                        currentRead?.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Read already finished.
                    }
                }));
            }
            try
            {
                while (true)
                {
                    if (!await RemoveAbortedAsync().ConfigureAwait(false))
                        return FanOutOutcome.AllReceiversAborted;

                    ReadResult result;
                    using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(senderAborted))
                    {
                        currentRead = readCts;
                        try
                        {
                            result = await reader.ReadAsync(readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!senderAborted.IsCancellationRequested)
                        {
                            // A receiver aborted while the sender was stalled;
                            // loop around to drop it and keep reading.
                            continue;
                        }
                        finally
                        {
                            currentRead = null;
                        }
                    }
                    var buffer = result.Buffer;
                    if (result.IsCanceled && !senderAborted.IsCancellationRequested)
                    {
                        reader.AdvanceTo(buffer.Start);
                        continue;
                    }
                    try
                    {
                        if (buffer.Length > 0)
                        {
                            var flushes = new Task?[active.Count];
                            for (var i = 0; i < active.Count; i++)
                            {
                                try
                                {
                                    foreach (var segment in buffer)
                                        active[i].Writer.Write(segment.Span);
                                    flushes[i] = FlushAsync(active[i]);
                                }
                                catch (Exception)
                                {
                                    // Writer already completed/aborted; dropped below.
                                    flushes[i] = null;
                                }
                            }
                            var started = new List<Task>();
                            foreach (var flush in flushes)
                                if (flush is not null)
                                    started.Add(flush);
                            try
                            {
                                await Task.WhenAll(started).ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                // Per-receiver failures are handled just below.
                            }
                            for (var i = active.Count - 1; i >= 0; i--)
                            {
                                if (flushes[i] is null || flushes[i]!.IsFaulted || flushes[i]!.IsCanceled)
                                {
                                    var receiver = active[i];
                                    active.RemoveAt(i);
                                    if (receiver.TryMarkAbortedNotified())
                                        await onReceiverAborted(receiver).ConfigureAwait(false);
                                }
                            }
                            if (active.Count == 0)
                                return FanOutOutcome.AllReceiversAborted;
                        }
                    }
                    finally
                    {
                        reader.AdvanceTo(buffer.End);
                    }
                    if (result.IsCanceled)
                        throw new OperationCanceledException(senderAborted);
                    if (result.IsCompleted)
                        return FanOutOutcome.Completed;
                }
            }
            finally
            {
                foreach (var registration in registrations)
                    registration.Dispose();
            }

            async Task<bool> RemoveAbortedAsync()
            {
                for (var i = active.Count - 1; i >= 0; i--)
                {
                    if (active[i].Aborted.IsCancellationRequested)
                    {
                        var receiver = active[i];
                        active.RemoveAt(i);
                        if (receiver.TryMarkAbortedNotified())
                            await onReceiverAborted(receiver).ConfigureAwait(false);
                    }
                }
                return active.Count > 0;
            }

            static async Task FlushAsync(FanOutReceiver receiver)
            {
                var result = await receiver.Writer.FlushAsync(receiver.Aborted).ConfigureAwait(false);
                if (result.IsCanceled || result.IsCompleted)
                    throw new OperationCanceledException(receiver.Aborted);
            }
        }
    }
}
