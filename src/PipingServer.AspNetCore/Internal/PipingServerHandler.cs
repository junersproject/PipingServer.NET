using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace PipingServer.AspNetCore.Internal
{
    /// <summary>
    /// Dispatches reserved paths and pipe paths, drives the rendezvous and
    /// the sender-to-receivers fan-out. Behavior follows upstream
    /// nwtgck/piping-server unless noted.
    /// </summary>
    internal sealed partial class PipingServerHandler
    {
        static readonly HashSet<string> ReservedPaths = new(StringComparer.Ordinal)
        {
            "/", "/noscript", "/version", "/help", "/favicon.ico", "/robots.txt",
        };

        readonly RendezvousStore store;
        readonly PipingServerOptions options;
        readonly ILogger<PipingServerHandler> logger;

        public PipingServerHandler(
            RendezvousStore store,
            IOptions<PipingServerOptions> options,
            ILogger<PipingServerHandler> logger)
        {
            this.store = store;
            this.options = options.Value;
            this.logger = logger;
        }

        public async Task HandleAsync(HttpContext context, string prefix)
        {
            var path = RelativePath(context);
            var method = context.Request.Method;
            var isReserved = ReservedPaths.Contains(path);
            if (isReserved && (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)))
            {
                await HandleReservedAsync(context, prefix, path).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPost(method) || HttpMethods.IsPut(method))
            {
                if (isReserved)
                {
                    await WriteErrorAsync(context, 400,
                        $"[ERROR] Cannot send to the reserved path '{path}'. (e.g. '/mypath123')\n").ConfigureAwait(false);
                    return;
                }
                if (context.Request.Headers.ContainsKey(HeaderNames.ContentRange))
                {
                    await WriteErrorAsync(context, 400,
                        $"[ERROR] Content-Range is not supported for now in {method}\n").ConfigureAwait(false);
                    return;
                }
                await HandleSenderAsync(context, prefix, path).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsGet(method))
            {
                await HandleReceiverAsync(context, prefix, path).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsOptions(method))
            {
                HandleOptions(context);
                return;
            }
            context.Response.Headers[HeaderNames.Allow] = "GET, HEAD, POST, PUT, OPTIONS";
            await WriteErrorAsync(context, 405, $"[ERROR] Unsupported method: {method}.\n").ConfigureAwait(false);
        }

        static string RelativePath(HttpContext context)
        {
            var value = context.Request.RouteValues.TryGetValue("path", out var raw)
                ? raw as string
                : null;
            return "/" + (value ?? string.Empty);
        }

        string MountPath(HttpContext context, string prefix)
            => context.Request.PathBase.Value + prefix;

        async Task HandleReservedAsync(HttpContext context, string prefix, string path)
        {
            var response = context.Response;
            var mountPath = MountPath(context, prefix);
            switch (path)
            {
                case "/":
                    response.ContentType = "text/html";
                    await WriteBodyAsync(context, Pages.Index(options.Version, mountPath)).ConfigureAwait(false);
                    break;
                case "/noscript":
                {
                    var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
                    response.ContentType = "text/html";
                    response.Headers["Content-Security-Policy"] = $"default-src 'none'; style-src 'nonce-{nonce}'; form-action 'self'";
                    var query = context.Request.Query;
                    var page = Pages.Noscript(
                        options.Version,
                        mountPath,
                        query.TryGetValue("path", out var p) ? p.ToString() : string.Empty,
                        query.TryGetValue("mode", out var m) ? m.ToString() : "file",
                        nonce);
                    await WriteBodyAsync(context, page).ConfigureAwait(false);
                    break;
                }
                case "/version":
                    response.Headers[HeaderNames.AccessControlAllowOrigin] = "*";
                    response.ContentType = "text/plain";
                    await WriteBodyAsync(context, options.Version + "\n").ConfigureAwait(false);
                    break;
                case "/help":
                {
                    response.Headers[HeaderNames.AccessControlAllowOrigin] = "*";
                    response.ContentType = "text/plain";
                    var forwardedProto = context.Request.Headers["X-Forwarded-Proto"].ToString();
                    var scheme = context.Request.IsHttps ||
                        forwardedProto.Contains("https", StringComparison.OrdinalIgnoreCase)
                        ? "https"
                        : "http";
                    var host = context.Request.Host.HasValue ? context.Request.Host.Value : "hostname";
                    var url = $"{scheme}://{host}{mountPath}";
                    await WriteBodyAsync(context, Pages.Help(url, options.Version)).ConfigureAwait(false);
                    break;
                }
                case "/favicon.ico":
                    response.StatusCode = StatusCodes.Status204NoContent;
                    break;
                case "/robots.txt":
                    response.StatusCode = StatusCodes.Status404NotFound;
                    response.ContentLength = 0;
                    break;
            }
        }

        static void HandleOptions(HttpContext context)
        {
            var response = context.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.Headers[HeaderNames.AccessControlAllowOrigin] = "*";
            response.Headers[HeaderNames.AccessControlAllowMethods] = "GET, HEAD, POST, PUT, OPTIONS";
            response.Headers[HeaderNames.AccessControlAllowHeaders] = "Content-Type, Content-Disposition, X-Piping";
            if (context.Request.Headers.TryGetValue("Access-Control-Request-Private-Network", out var privateNetwork) &&
                privateNetwork == "true")
                response.Headers["Access-Control-Allow-Private-Network"] = "true";
            response.Headers["Vary"] = "Access-Control-Request-Private-Network";
            response.Headers[HeaderNames.AccessControlExposeHeaders] = "Access-Control-Allow-Headers";
            response.Headers[HeaderNames.AccessControlMaxAge] = "86400";
            response.ContentLength = 0;
        }

        static async Task WriteBodyAsync(HttpContext context, string body)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.ContentLength = bytes.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.BodyWriter.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }

        static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
        {
            var response = context.Response;
            if (response.HasStarted)
                return;
            response.StatusCode = statusCode;
            response.ContentType = "text/plain";
            response.Headers[HeaderNames.AccessControlAllowOrigin] = "*";
            await WriteBodyAsync(context, message).ConfigureAwait(false);
        }

        bool TryParseReceivers(HttpContext context, bool sender, out int receivers, out string? error)
        {
            receivers = 1;
            error = null;
            if (!context.Request.Query.TryGetValue("n", out var values))
                return true;
            if (!int.TryParse(values.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out receivers))
            {
                // The two wordings differ upstream; keep both.
                error = sender
                    ? "[ERROR] Invalid \"n\" query parameter\n"
                    : "[ERROR] Invalid query parameter \"n\"\n";
                return false;
            }
            if (receivers <= 0)
            {
                error = $"[ERROR] n should > 0, but n = {receivers}.\n";
                return false;
            }
            return true;
        }
        enum WaitOutcome
        {
            Completed,
            Aborted,
            TimedOut,
        }

        async Task<(WaitOutcome, T?)> WaitAsync<T>(Task<T> task, HttpContext context, bool applyWaitingTimeout)
        {
            var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = context.RequestAborted.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(), aborted);
            using var timeoutCts = new CancellationTokenSource();
            Task? timeout = applyWaitingTimeout && options.WaitingTimeout is { } waiting
                ? Task.Delay(waiting, timeoutCts.Token)
                : null;
            try
            {
                var candidates = timeout is null
                    ? new Task[] { task, aborted.Task }
                    : new Task[] { task, aborted.Task, timeout };
                var completed = await Task.WhenAny(candidates).ConfigureAwait(false);
                // Abort/timeout win over a simultaneously completed task:
                // the client is gone either way, and callers handle the
                // establishment race via Unregister* returning the pipe.
                if (aborted.Task.IsCompleted)
                    return (WaitOutcome.Aborted, default);
                if (completed == task && timeout?.IsCompleted != true)
                    return (WaitOutcome.Completed, await task.ConfigureAwait(false));
                return (WaitOutcome.TimedOut, default);
            }
            finally
            {
                timeoutCts.Cancel();
            }
        }

        async Task HandleSenderAsync(HttpContext context, string prefix, string path)
        {
            if (!TryParseReceivers(context, sender: true, out var receivers, out var parseError))
            {
                await WriteErrorAsync(context, 400, parseError!).ConfigureAwait(false);
                return;
            }
            var senderContentType = context.Request.Headers[HeaderNames.ContentType].ToString();
            if (IsMultipartFormData(senderContentType) &&
                (!MediaTypeHeaderValue.TryParse(senderContentType, out var senderMediaType) ||
                 senderMediaType.Boundary is not { Length: > 0 }))
            {
                await WriteErrorAsync(context, 400,
                    "[ERROR] Failed to parse multipart/form-data.\n").ConfigureAwait(false);
                return;
            }
            var key = prefix + "\n" + path;
            var registration = store.RegisterSender(key, path, receivers, context);
            if (registration.Error is not null)
            {
                await WriteErrorAsync(context, 400, registration.Error).ConfigureAwait(false);
                return;
            }
            var slot = registration.Slot!;
            LogSenderConnected(path, receivers);
            using var monitorCts = new CancellationTokenSource();
            var monitor = MonitorDisconnectAsync(context, monitorCts.Token);
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/plain";
            context.Response.Headers[HeaderNames.AccessControlAllowOrigin] = "*";
            try
            {
                await WriteInfoAsync(slot, $"[INFO] Waiting for {receivers} receiver(s)...\n").ConfigureAwait(false);
                if (slot.ReceiversAtRegistration > 0)
                    await WriteInfoAsync(slot,
                        $"[INFO] {slot.ReceiversAtRegistration} receiver(s) has/have been connected.\n").ConfigureAwait(false);
                slot.WaitingMessageWritten.TrySetResult();
                var (outcome, pipe) = await WaitAsync(slot.Established.Task, context, applyWaitingTimeout: true)
                    .ConfigureAwait(false);
                switch (outcome)
                {
                    case WaitOutcome.Aborted:
                    case WaitOutcome.TimedOut:
                        // Establishment may have raced with the abort/timeout;
                        // then the transfer (and its cleanup) must still run.
                        if (store.UnregisterSender(key, slot) is { } raced)
                        {
                            await TransferAsync(raced).ConfigureAwait(false);
                            return;
                        }
                        if (outcome == WaitOutcome.TimedOut)
                            await WriteInfoAsync(slot, "[ERROR] Waiting for receiver(s) timed out.\n").ConfigureAwait(false);
                        return;
                    default:
                        await TransferAsync(pipe!).ConfigureAwait(false);
                        return;
                }
            }
            catch (Exception) when (slot.Established.Task.IsCompletedSuccessfully)
            {
                await TransferAfterUnexpectedExceptionAsync(slot).ConfigureAwait(false);
            }
            finally
            {
                slot.WaitingMessageWritten.TrySetResult();
                // Receiver handlers announce on this response; do not return
                // (and let Kestrel recycle the context) while they may write.
                await slot.WaitPendingReceiverInfosAsync().ConfigureAwait(false);
                monitorCts.Cancel();
                await monitor.ConfigureAwait(false);
            }
        }

        // Defensive: an unexpected exception after establishment must
        // still run transfer cleanup instead of leaking the path and
        // hanging receivers.
        async Task TransferAfterUnexpectedExceptionAsync(SenderSlot slot)
            => await TransferAsync(await slot.Established.Task.ConfigureAwait(false))
                .ConfigureAwait(false);

        async Task HandleReceiverAsync(HttpContext context, string prefix, string path)
        {
            if (context.Request.Headers.TryGetValue("Service-Worker", out var serviceWorker) &&
                serviceWorker == "script")
            {
                await WriteErrorAsync(context, 400,
                    "[ERROR] Service Worker registration is rejected.\n").ConfigureAwait(false);
                return;
            }
            if (!TryParseReceivers(context, sender: false, out var receivers, out var parseError))
            {
                await WriteErrorAsync(context, 400, parseError!).ConfigureAwait(false);
                return;
            }
            var key = prefix + "\n" + path;
            var registration = store.RegisterReceiver(key, path, receivers, context);
            if (registration.Error is not null)
            {
                await WriteErrorAsync(context, 400, registration.Error).ConfigureAwait(false);
                return;
            }
            var slot = registration.Slot!;
            LogReceiverConnected(path, receivers);
            using var monitorCts = new CancellationTokenSource();
            var monitor = MonitorDisconnectAsync(context, monitorCts.Token);
            EstablishedPipe? pipe = null;
            try
            {
                if (registration.Sender is { } sender)
                {
                    using var announceCts = CancellationTokenSource.CreateLinkedTokenSource(
                        context.RequestAborted);
                    var announceTask = AnnounceReceiverAsync(sender, announceCts.Token);
                    var announce = announceTask.ContinueWith(
                        static _ => true, CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    var (announceOutcome, _) = await WaitAsync(announce, context, applyWaitingTimeout: true)
                        .ConfigureAwait(false);
                    if (announceOutcome != WaitOutcome.Completed)
                    {
                        // Cancel and await the announce so it cannot write to
                        // the sender (or read this context) after we return.
                        announceCts.Cancel();
                        await announceTask.ConfigureAwait(false);
                        pipe = store.UnregisterReceiver(key, slot);
                        if (pipe is null)
                        {
                            if (announceOutcome == WaitOutcome.TimedOut)
                                await WriteErrorAsync(context, 400,
                                    "[ERROR] Waiting for a sender timed out.\n").ConfigureAwait(false);
                            return;
                        }
                    }
                }
                if (pipe is null)
                {
                    pipe = await WaitForPipeAsync(context, key, slot).ConfigureAwait(false);
                    if (pipe is null)
                        return;
                }
                // From here the sender handler drives this response. Stay
                // until the transfer completes so Kestrel cannot recycle
                // this HttpContext while it is still being written to.
                try
                {
                    var (headersOutcome, headers) = await WaitAsync(
                        pipe!.HeadersReady.Task, context, applyWaitingTimeout: false).ConfigureAwait(false);
                    if (headersOutcome != WaitOutcome.Completed)
                        return;
                    if (headers!.ErrorMessage is not null)
                    {
                        await WriteErrorAsync(context, 400, headers.ErrorMessage).ConfigureAwait(false);
                        return;
                    }
                    if (headers.Headers is null)
                    {
                        context.Abort();
                        return;
                    }
                    if (!await WriteReceiverHeadersAsync(context, headers.Headers).ConfigureAwait(false))
                        return;
                    slot.Ready.TrySetResult(true);
                }
                finally
                {
                    slot.Ready.TrySetResult(false);
                    await slot.Completion.Task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                await HandleReceiverCancellationAsync(key, slot, pipe).ConfigureAwait(false);
            }
            finally
            {
                slot.Ready.TrySetResult(false);
                monitorCts.Cancel();
                await monitor.ConfigureAwait(false);
            }
        }

        internal async Task<EstablishedPipe?> WaitForPipeAsync(
            HttpContext context, string key, ReceiverSlot slot)
        {
            var (outcome, established) = await WaitAsync(
                slot.Established.Task, context, applyWaitingTimeout: true).ConfigureAwait(false);
            if (outcome == WaitOutcome.Completed)
                return established;
            var pipe = store.UnregisterReceiver(key, slot);
            if (pipe is null && outcome == WaitOutcome.TimedOut)
                await WriteErrorAsync(context, 400,
                    "[ERROR] Waiting for a sender timed out.\n").ConfigureAwait(false);
            return pipe;
        }

        internal async Task HandleReceiverCancellationAsync(
            string key, ReceiverSlot slot, EstablishedPipe? pipe)
        {
            if (store.UnregisterReceiver(key, slot) is { } raced && pipe is null)
            {
                slot.Ready.TrySetResult(false);
                await raced.Receivers
                    .First(r => ReferenceEquals(r, slot)).Completion.Task.ConfigureAwait(false);
            }
        }

        // Kestrel does not reliably notice a client disconnect while the
        // handler is idle (not reading the request body or writing the
        // response), so RequestAborted can stay unfired while a sender is
        // stalled. Poll the socket (when the host exposes it) and abort the
        // context on close, which fires RequestAborted for the fan-out.
        internal async Task MonitorDisconnectAsync(HttpContext context, CancellationToken cancellationToken)
        {
            var socket = context.Features.Get<IConnectionSocketFeature>()?.Socket;
            if (socket is null)
                return;
            try
            {
                while (!cancellationToken.IsCancellationRequested &&
                       !context.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    bool closed;
                    try
                    {
                        closed = socket.Poll(0, SelectMode.SelectError) ||
                            (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
                    }
                    catch (Exception)
                    {
                        closed = true;
                    }
                    if (closed)
                    {
                        context.Abort();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        async Task AnnounceReceiverAsync(SenderSlot sender, CancellationToken cancellationToken)
        {
            try
            {
                await sender.WaitingMessageWritten.Task
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                await WriteInfoAsync(sender, "[INFO] A receiver was connected.\n", cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Receiver went away before announcing; nothing to say.
            }
            finally
            {
                sender.CompletePendingReceiverInfo();
            }
        }

        static async Task<bool> WriteReceiverHeadersAsync(HttpContext context, ReceiverHeaders headers)
        {
            var response = context.Response;
            response.StatusCode = StatusCodes.Status200OK;
            if (headers.ContentType is { } contentType)
                response.Headers[HeaderNames.ContentType] = contentType;
            if (headers.ContentLength is { } contentLength)
                response.ContentLength = contentLength;
            if (headers.ContentDisposition is { } contentDisposition)
                response.Headers[HeaderNames.ContentDisposition] = contentDisposition;
            // Upstream passes an empty array when the sender sent no
            // X-Piping, which Node omits from the response entirely.
            // Only set the header when the sender actually sent it.
            if (headers.XPiping.Count > 0)
            {
                response.Headers["X-Piping"] = headers.XPiping;
                response.Headers[HeaderNames.AccessControlExposeHeaders] = "X-Piping";
            }
            response.Headers[HeaderNames.AccessControlAllowOrigin] = "*";
            response.Headers["X-Robots-Tag"] = "none";
            try
            {
                var flush = await response.BodyWriter.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                return !flush.IsCanceled && !flush.IsCompleted;
            }
            catch (Exception)
            {
                // Do not leave a half-valid response for Kestrel to finish.
                try { context.Abort(); } catch (Exception) { }
                return false;
            }
        }

        async Task<bool> WriteInfoAsync(
            SenderSlot slot, string message, CancellationToken cancellationToken = default)
        {
            var acquired = false;
            try
            {
                await slot.InfoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
                var writer = slot.Context.Response.BodyWriter;
                writer.Write(Encoding.UTF8.GetBytes(message));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    slot.Context.RequestAborted, cancellationToken);
                var flush = await writer.FlushAsync(linked.Token).ConfigureAwait(false);
                return !flush.IsCanceled && !flush.IsCompleted;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (acquired)
                    slot.InfoLock.Release();
            }
        }
        async Task TransferAsync(EstablishedPipe pipe)
        {
            var sender = pipe.Sender;
            var senderContext = sender.Context;
            var abortedReceivers = 0;
            PipeReader? reader = null;
            IDisposable? multipartStream = null;
            try
            {
                await sender.WaitPendingReceiverInfosAsync()
                    .WaitAsync(senderContext.RequestAborted).ConfigureAwait(false);
                LogEstablished(pipe.Path, pipe.Receivers.Length);
                await WriteInfoAsync(sender,
                    $"[INFO] Start sending to {pipe.Receivers.Length} receiver(s)!\n").ConfigureAwait(false);

                PreparedBody prepared;
                using (var prepareCts = CancellationTokenSource.CreateLinkedTokenSource(
                           senderContext.RequestAborted))
                {
                    var registrations = pipe.Receivers
                        .Select(r => r.Context.RequestAborted.Register(() =>
                        {
                            if (pipe.Receivers.All(
                                    x => x.Context.RequestAborted.IsCancellationRequested))
                                prepareCts.Cancel();
                        }))
                        .ToArray();
                    try
                    {
                        prepared = await PrepareBodyAsync(senderContext, prepareCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (!senderContext.RequestAborted.IsCancellationRequested)
                    {
                        // All receivers went away before the body was ready.
                        pipe.HeadersReady.TrySetResult(HeadersOutcome.Abort);
                        await WriteInfoAsync(sender,
                            "[INFO] All receiver(s) was/were aborted halfway.\n")
                            .ConfigureAwait(false);
                        return;
                    }
                    finally
                    {
                        foreach (var registration in registrations)
                            registration.Dispose();
                    }
                }
                if (prepared.Error is not null)
                {
                    pipe.HeadersReady.TrySetResult(HeadersOutcome.Error(prepared.Error));
                    await WriteInfoAsync(sender, "[ERROR] Failed to send.\n").ConfigureAwait(false);
                    return;
                }
                reader = prepared.Reader;
                multipartStream = prepared.Disposable;
                pipe.HeadersReady.TrySetResult(HeadersOutcome.Success(prepared.Headers!));

                var readyTask = Task.WhenAll(pipe.Receivers.Select(r => r.Ready.Task));
                var senderAborted = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                bool[] ready;
                using (senderContext.RequestAborted.Register(
                           static state => ((TaskCompletionSource)state!).TrySetResult(), senderAborted))
                {
                    if (await Task.WhenAny(readyTask, senderAborted.Task).ConfigureAwait(false) != readyTask)
                        throw new OperationCanceledException(senderContext.RequestAborted);
                    ready = await readyTask.ConfigureAwait(false);
                }
                var active = new List<ReceiverSlot>();
                for (var i = 0; i < pipe.Receivers.Length; i++)
                {
                    if (ready[i])
                    {
                        active.Add(pipe.Receivers[i]);
                    }
                    else
                    {
                        Interlocked.Increment(ref abortedReceivers);
                        LogReceiverAborted(pipe.Path);
                        await WriteInfoAsync(sender, "[INFO] A receiver aborted.\n").ConfigureAwait(false);
                    }
                }
                if (active.Count == 0)
                {
                    await WriteInfoAsync(sender,
                        "[INFO] All receiver(s) was/were aborted halfway.\n").ConfigureAwait(false);
                    return;
                }

                var abortedSlots = new HashSet<ReceiverSlot>();
                var outcome = await PipeFanOut.RunAsync(
                    reader!,
                    active.Select(r => new FanOutReceiver(
                        r.Context.Response.BodyWriter, r.Context.RequestAborted, r)).ToArray(),
                    senderContext.RequestAborted,
                    async receiver =>
                    {
                        Interlocked.Increment(ref abortedReceivers);
                        abortedSlots.Add((ReceiverSlot)receiver.Tag!);
                        LogReceiverAborted(pipe.Path);
                        await WriteInfoAsync(sender, "[INFO] A receiver aborted.\n").ConfigureAwait(false);
                    }).ConfigureAwait(false);

                if (outcome == FanOutOutcome.AllReceiversAborted)
                {
                    await WriteInfoAsync(sender,
                        "[INFO] All receiver(s) was/were aborted halfway.\n").ConfigureAwait(false);
                    return;
                }

                foreach (var receiver in active.Where(r => !abortedSlots.Contains(r)))
                {
                    try
                    {
                        await receiver.Context.Response.BodyWriter.CompleteAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref abortedReceivers);
                        LogReceiverAborted(pipe.Path);
                        await WriteInfoAsync(sender, "[INFO] A receiver aborted.\n").ConfigureAwait(false);
                    }
                }
                LogTransferCompleted(pipe.Path);
                await WriteInfoAsync(sender, "[INFO] Sent successfully!\n").ConfigureAwait(false);
                if (Volatile.Read(ref abortedReceivers) == 0)
                    await WriteInfoAsync(sender,
                        "[INFO] All receiver(s) was/were received successfully.\n").ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Sender disconnected or its body failed mid-transfer:
                // receivers cannot be completed normally, so drop them
                // (upstream destroys the receiver connections).
                LogTransferFailed(e, pipe.Path);
                pipe.HeadersReady.TrySetResult(HeadersOutcome.Abort);
                foreach (var receiver in pipe.Receivers)
                {
                    try
                    {
                        receiver.Context.Abort();
                    }
                    catch (Exception)
                    {
                        // Already gone.
                    }
                }
                await WriteInfoAsync(sender, "[ERROR] Failed to send.\n").ConfigureAwait(false);
            }
            finally
            {
                pipe.HeadersReady.TrySetResult(HeadersOutcome.Abort);
                foreach (var receiver in pipe.Receivers)
                    receiver.Completion.TrySetResult();
                if (reader is not null && multipartStream is not null)
                    await reader.CompleteAsync().ConfigureAwait(false);
                multipartStream?.Dispose();
                store.RemoveEstablished(pipe.Key);
            }
        }

        internal sealed record PreparedBody(
            PipeReader? Reader,
            ReceiverHeaders? Headers,
            IDisposable? Disposable,
            string? Error);

        internal async Task<PreparedBody> PrepareBodyAsync(HttpContext senderContext, CancellationToken cancellationToken)
        {
            var request = senderContext.Request;
            var xPiping = request.Headers["X-Piping"];
            var contentType = request.Headers[HeaderNames.ContentType];
            var isMultipart = IsMultipartFormData(contentType.ToString());
            if (!isMultipart)
            {
                return new PreparedBody(
                    request.BodyReader,
                    new ReceiverHeaders(
                        RewriteContentType(contentType),
                        request.ContentLength,
                        HeaderOrNull(request.Headers, HeaderNames.ContentDisposition),
                        xPiping),
                    null,
                    null);
            }

            // Multipart is the one place a Stream remains: MultipartReader is
            // Stream-based. It is isolated here; the part body re-enters the
            // PipeReader fan-out. Only the first part is transferred, as
            // upstream. X-Piping comes from the outer request.
            if (!MediaTypeHeaderValue.TryParse(contentType.ToString(), out var mediaType) ||
                mediaType.Boundary is not { Length: > 0 } boundary)
                return new PreparedBody(null, null, null,
                    "[ERROR] Failed to parse multipart/form-data.\n");
            var stream = request.BodyReader.AsStream(leaveOpen: true);
            try
            {
                var multipart = new MultipartReader(
                    HeaderUtilities.RemoveQuotes(boundary).Value!, stream)
                {
                    BodyLengthLimit = null,
                };
                var section = await multipart.ReadNextSectionAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (section is null)
                {
                    stream.Dispose();
                    return new PreparedBody(null, null, null,
                        "[ERROR] Failed to parse multipart/form-data.\n");
                }
                long? partContentLength = null;
                if (section.Headers is not null &&
                    section.Headers.TryGetValue(HeaderNames.ContentLength, out var partLength) &&
                    long.TryParse(partLength.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    partContentLength = parsed;
                var headers = new ReceiverHeaders(
                    section.Headers is null
                        ? null
                        : SanitizePartHeader(RewriteContentType(HeaderOrNull(section.Headers, HeaderNames.ContentType) ?? StringValues.Empty)),
                    partContentLength,
                    section.Headers is null
                        ? null
                        : SanitizePartHeader(HeaderOrNull(section.Headers, HeaderNames.ContentDisposition)),
                    xPiping);
                return new PreparedBody(
                    PipeReader.Create(section.Body, new StreamPipeReaderOptions(leaveOpen: true)),
                    headers, stream, null);
            }
            catch (OperationCanceledException)
            {
                stream.Dispose();
                throw;
            }
            catch (Exception e)
            {
                LogMultipartFailed(e);
                stream.Dispose();
                return new PreparedBody(null, null, null,
                    "[ERROR] Failed to parse multipart/form-data.\n");
            }
        }

        static StringValues? HeaderOrNull(IDictionary<string, StringValues> headers, string name)
            => headers.TryGetValue(name, out var values) ? values : (StringValues?)null;

        // Upstream rewrites text/html to text/plain so transferred HTML is
        // not rendered in the receiver's browser. Every value/segment is
        // inspected so a duplicated text/html cannot slip past.
        internal static StringValues? RewriteContentType(StringValues value)
        {
            if (value.Count == 0)
                return null;
            foreach (var item in value)
            {
                if (item is null)
                    continue;
                foreach (var segment in SplitOutsideQuotes(item))
                {
                    var semicolon = segment.IndexOf(';');
                    var mime = (semicolon >= 0 ? segment.Substring(0, semicolon) : segment).Trim();
                    if (string.Equals(mime, "text/html", StringComparison.OrdinalIgnoreCase))
                        return new StringValues(
                            "text/plain" + (semicolon >= 0 ? segment.Substring(semicolon) : string.Empty));
                }
            }
            return value;
        }

        // Multipart part headers are decoded as UTF-8 and may carry
        // non-ASCII (e.g. a Japanese filename), which Kestrel rejects in
        // response headers. Percent-encode non-ASCII/control bytes so the
        // header stays valid; ASCII values pass through unchanged.
        internal static StringValues? SanitizePartHeader(StringValues? value)
        {
            if (value is null)
                return null;
            var sanitized = new string[value.Value.Count];
            for (var i = 0; i < sanitized.Length; i++)
            {
                var item = value.Value[i] ?? string.Empty;
                if (item.All(c => c is >= ' ' and <= '~'))
                {
                    sanitized[i] = item;
                    continue;
                }
                var builder = new StringBuilder(item.Length);
                foreach (var c in item)
                {
                    if (c is >= ' ' and <= '~')
                        builder.Append(c);
                    else
                        foreach (var b in Encoding.UTF8.GetBytes(c.ToString()))
                            builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
                sanitized[i] = builder.ToString();
            }
            return new StringValues(sanitized);
        }

        static bool IsMultipartFormData(string contentType)
            => MediaTypeHeaderValue.TryParse(contentType, out var mediaType) &&
               mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase);

        internal static string[] SplitOutsideQuotes(string value)
        {
            var segments = new List<string>();
            var inQuotes = false;
            var start = 0;
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == '\\' && inQuotes)
                    i++;
                else if (value[i] == '"')
                    inQuotes = !inQuotes;
                else if (value[i] == ',' && !inQuotes)
                {
                    segments.Add(value[start..i]);
                    start = i + 1;
                }
            }
            segments.Add(value[start..]);
            return segments.ToArray();
        }

        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Sender connected: path='{Path}', receivers={Receivers}")]
        partial void LogSenderConnected(string path, int receivers);

        [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Receiver connected: path='{Path}', receivers={Receivers}")]
        partial void LogReceiverConnected(string path, int receivers);

        [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Established: path='{Path}', receivers={Receivers}")]
        partial void LogEstablished(string path, int receivers);

        [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Receiver aborted: path='{Path}'")]
        partial void LogReceiverAborted(string path);

        [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Transfer completed: path='{Path}'")]
        partial void LogTransferCompleted(string path);

        [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Transfer failed: path='{Path}'")]
        partial void LogTransferFailed(Exception exception, string path);

        [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "Multipart parse failed")]
        partial void LogMultipartFailed(Exception exception);
    }
}
