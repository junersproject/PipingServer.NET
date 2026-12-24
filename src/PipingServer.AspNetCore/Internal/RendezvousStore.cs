using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace PipingServer.AspNetCore.Internal
{
    /// <summary>Headers forwarded from a sender to its receivers.</summary>
    internal sealed record ReceiverHeaders(
        StringValues? ContentType,
        long? ContentLength,
        StringValues? ContentDisposition,
        StringValues XPiping);

    /// <summary>Outcome delivered to receivers once sender headers are known.</summary>
    internal sealed record HeadersOutcome(ReceiverHeaders? Headers, string? ErrorMessage)
    {
        public static HeadersOutcome Success(ReceiverHeaders headers) => new(headers, null);
        public static HeadersOutcome Error(string message) => new(null, message);
        public static HeadersOutcome Abort { get; } = new(null, null);
    }

    internal sealed class SenderSlot
    {
        public SenderSlot(HttpContext context, int receiversAtRegistration)
        {
            Context = context;
            ReceiversAtRegistration = receiversAtRegistration;
        }

        public HttpContext Context { get; }
        public int ReceiversAtRegistration { get; }
        public TaskCompletionSource<EstablishedPipe> Established { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Serializes [INFO] writes: receiver handlers announce themselves on
        // the sender response while the sender handler owns the rest.
        public SemaphoreSlim InfoLock { get; } = new(1, 1);
        public TaskCompletionSource WaitingMessageWritten { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        int pendingReceiverInfos;
        TaskCompletionSource? pendingReceiverInfosZero;

        public void AddPendingReceiverInfo()
        {
            lock (this)
            {
                pendingReceiverInfos++;
                pendingReceiverInfosZero ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void CompletePendingReceiverInfo()
        {
            TaskCompletionSource? zero = null;
            lock (this)
            {
                pendingReceiverInfos--;
                if (pendingReceiverInfos == 0)
                {
                    zero = pendingReceiverInfosZero;
                    pendingReceiverInfosZero = null;
                }
            }
            zero?.TrySetResult();
        }

        public Task WaitPendingReceiverInfosAsync()
        {
            lock (this)
                return pendingReceiverInfos == 0
                    ? Task.CompletedTask
                    : (pendingReceiverInfosZero ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    internal sealed class ReceiverSlot
    {
        public ReceiverSlot(HttpContext context) => Context = context;

        public HttpContext Context { get; }
        public TaskCompletionSource<EstablishedPipe> Established { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Set by the receiver handler after it wrote (or failed to write) the
        // response headers: true = ready to receive the body.
        public TaskCompletionSource<bool> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Set by the sender handler when the transfer is over.
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class EstablishedPipe
    {
        public EstablishedPipe(string key, string path, SenderSlot sender, ReceiverSlot[] receivers)
        {
            Key = key;
            Path = path;
            Sender = sender;
            Receivers = receivers;
        }

        public string Key { get; }
        public string Path { get; }
        public SenderSlot Sender { get; }
        public ReceiverSlot[] Receivers { get; }
        public TaskCompletionSource<HeadersOutcome> HeadersReady { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Registration<TSlot> where TSlot : class
    {
        Registration(TSlot? slot, EstablishedPipe? established, string? error, SenderSlot? sender)
        {
            Slot = slot;
            Established = established;
            Error = error;
            Sender = sender;
        }

        public TSlot? Slot { get; }
        public EstablishedPipe? Established { get; }
        public string? Error { get; }
        /// <summary>The already-connected sender, when a receiver joins one.</summary>
        public SenderSlot? Sender { get; }

        public static Registration<TSlot> Success(TSlot slot, EstablishedPipe? established, SenderSlot? sender = null)
            => new(slot, established, null, sender);
        public static Registration<TSlot> Failure(string error) => new(null, null, error, null);
    }

    /// <summary>
    /// Path → pending rendezvous / established transfer registry. All state
    /// transitions are serialized under one lock; paths are case-sensitive.
    /// </summary>
    internal sealed class RendezvousStore
    {
        sealed class Session
        {
            public Session(int receivers) => ReceiversRequired = receivers;
            public int ReceiversRequired { get; }
            public SenderSlot? Sender { get; set; }
            public List<ReceiverSlot> Receivers { get; } = new();
        }

        readonly object gate = new();
        readonly Dictionary<string, Session> pending = new(StringComparer.Ordinal);
        readonly Dictionary<string, EstablishedPipe> established = new(StringComparer.Ordinal);

        public Registration<SenderSlot> RegisterSender(string key, string path, int receivers, HttpContext context)
        {
            lock (gate)
            {
                if (established.ContainsKey(key))
                    return Registration<SenderSlot>.Failure(EstablishedMessage(path));
                if (!pending.TryGetValue(key, out var session))
                {
                    session = new Session(receivers);
                    pending[key] = session;
                }
                else
                {
                    if (session.Sender is not null)
                        return Registration<SenderSlot>.Failure($"[ERROR] Another sender has been connected on '{path}'.\n");
                    if (receivers != session.ReceiversRequired)
                        return Registration<SenderSlot>.Failure(ReceiversMismatchMessage(session.ReceiversRequired, receivers));
                }
                var slot = new SenderSlot(context, session.Receivers.Count);
                session.Sender = slot;
                return Registration<SenderSlot>.Success(slot, TryEstablish(key, path, session));
            }
        }

        public Registration<ReceiverSlot> RegisterReceiver(string key, string path, int receivers, HttpContext context)
        {
            lock (gate)
            {
                if (established.ContainsKey(key))
                    return Registration<ReceiverSlot>.Failure(EstablishedMessage(path));
                if (!pending.TryGetValue(key, out var session))
                {
                    session = new Session(receivers);
                    pending[key] = session;
                }
                else
                {
                    if (receivers != session.ReceiversRequired)
                        return Registration<ReceiverSlot>.Failure(ReceiversMismatchMessage(session.ReceiversRequired, receivers));
                    if (session.Receivers.Count >= session.ReceiversRequired)
                        return Registration<ReceiverSlot>.Failure("[ERROR] The number of receivers has reached limits.\n");
                }
                var slot = new ReceiverSlot(context);
                session.Receivers.Add(slot);
                var sender = session.Sender;
                sender?.AddPendingReceiverInfo();
                return Registration<ReceiverSlot>.Success(slot, TryEstablish(key, path, session), sender);
            }
        }

        EstablishedPipe? TryEstablish(string key, string path, Session session)
        {
            if (session.Sender is null || session.Receivers.Count != session.ReceiversRequired)
                return null;
            pending.Remove(key);
            var pipe = new EstablishedPipe(key, path, session.Sender, session.Receivers.ToArray());
            established[key] = pipe;
            pipe.Sender.Established.TrySetResult(pipe);
            foreach (var receiver in pipe.Receivers)
                receiver.Established.TrySetResult(pipe);
            return pipe;
        }

        /// <summary>
        /// Removes a still-waiting sender (disconnect/timeout before
        /// establishment). Returns the established pipe when establishment
        /// raced with the disconnect/timeout: the caller must then run the
        /// transfer cleanup instead of just returning, or the path would
        /// leak and receivers would hang.
        /// </summary>
        public EstablishedPipe? UnregisterSender(string key, SenderSlot slot)
        {
            lock (gate)
            {
                if (established.TryGetValue(key, out var pipe) &&
                    ReferenceEquals(pipe.Sender, slot))
                    return pipe;
                if (pending.TryGetValue(key, out var session) && ReferenceEquals(session.Sender, slot))
                {
                    session.Sender = null;
                    RemoveIfEmpty(key, session);
                }
                return null;
            }
        }

        /// <summary>
        /// Removes a still-waiting receiver. Returns the established pipe
        /// when establishment raced with the disconnect/timeout; the caller
        /// must then stay until the transfer completes.
        /// </summary>
        public EstablishedPipe? UnregisterReceiver(string key, ReceiverSlot slot)
        {
            lock (gate)
            {
                if (established.TryGetValue(key, out var pipe) &&
                    Array.IndexOf(pipe.Receivers, slot) >= 0)
                    return pipe;
                if (pending.TryGetValue(key, out var session) && session.Receivers.Remove(slot))
                    RemoveIfEmpty(key, session);
                return null;
            }
        }

        void RemoveIfEmpty(string key, Session session)
        {
            if (session.Sender is null && session.Receivers.Count == 0)
                pending.Remove(key);
        }

        /// <summary>Ends an established transfer, making the path reusable.</summary>
        public void RemoveEstablished(string key)
        {
            lock (gate)
                established.Remove(key);
        }

        static string EstablishedMessage(string path)
            => $"[ERROR] Connection on '{path}' has been established already.\n";
        static string ReceiversMismatchMessage(int required, int actual)
            => $"[ERROR] The number of receivers should be {required} but {actual}.\n";
    }
}
