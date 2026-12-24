using System;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using PipingServer.AspNetCore.Internal;
using PipingServer.Tool;

namespace PipingServer.AspNetCore.Tests
{
    public class RendezvousStoreTests
    {
        static DefaultHttpContext Context() => new();

        [Test]
        public async Task SenderThenReceiversEstablishes()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("/path", "/path", 2, Context());
            await Assert.That(sender.Error).IsNull();
            await Assert.That(sender.Established).IsNull();
            var first = store.RegisterReceiver("/path", "/path", 2, Context());
            await Assert.That(first.Established).IsNull();
            await Assert.That(first.Sender).IsNotNull();
            var second = store.RegisterReceiver("/path", "/path", 2, Context());
            await Assert.That(second.Established).IsNotNull();
            await Assert.That(second.Established!.Receivers.Length).IsEqualTo(2);
            // Established path rejects newcomers until removed.
            await Assert.That(store.RegisterReceiver("/path", "/path", 2, Context()).Error).IsNotNull();
            await Assert.That(store.RegisterSender("/path", "/path", 2, Context()).Error).IsNotNull();
            store.RemoveEstablished("/path");
            await Assert.That(store.RegisterSender("/path", "/path", 1, Context()).Error).IsNull();
        }

        [Test]
        public async Task ReceiversThenSenderEstablishes()
        {
            var store = new RendezvousStore();
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            await Assert.That(receiver.Sender).IsNull();
            var sender = store.RegisterSender("/path", "/path", 1, Context());
            await Assert.That(sender.Established).IsNotNull();
            await Assert.That(sender.Slot!.ReceiversAtRegistration).IsEqualTo(1);
        }

        [Test]
        public async Task ConflictsAreRejected()
        {
            var store = new RendezvousStore();
            await Assert.That(store.RegisterSender("/path", "/path", 2, Context()).Error).IsNull();
            await Assert.That(store.RegisterSender("/path", "/path", 2, Context()).Error ?? string.Empty)
                .Contains("Another sender");
            await Assert.That(store.RegisterReceiver("/path", "/path", 3, Context()).Error ?? string.Empty)
                .Contains("should be 2 but 3");
            await Assert.That(store.RegisterReceiver("/path", "/path", 2, Context()).Error).IsNull();
            await Assert.That(store.RegisterReceiver("/path", "/path", 2, Context()).Error).IsNull();
        }

        [Test]
        public async Task ReceiverLimitIsRejected()
        {
            var store = new RendezvousStore();
            await Assert.That(store.RegisterReceiver("/path", "/path", 1, Context()).Error).IsNull();
            await Assert.That(store.RegisterReceiver("/path", "/path", 1, Context()).Error ?? string.Empty)
                .Contains("reached limits");
            await Assert.That(store.RegisterSender("/path", "/path", 2, Context()).Error ?? string.Empty)
                .Contains("should be 1 but 2");
        }

        [Test]
        public async Task UnregisterFreesPath()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("/path", "/path", 1, Context());
            store.UnregisterSender("/path", sender.Slot!);
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            await Assert.That(receiver.Error).IsNull();
            store.UnregisterReceiver("/path", receiver.Slot!);
            // A fresh rendezvous with a different n is possible again.
            await Assert.That(store.RegisterSender("/path", "/path", 3, Context()).Error).IsNull();
        }

        [Test]
        public async Task UnregisterAfterEstablishmentReturnsPipe()
        {
            // Establishment racing a disconnect/timeout must hand the pipe
            // back so cleanup runs instead of leaking the path.
            var store = new RendezvousStore();
            var sender = store.RegisterSender("/path", "/path", 1, Context());
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            await Assert.That(receiver.Established).IsNotNull();
            await Assert.That(store.UnregisterSender("/path", sender.Slot!))
                .IsSameReferenceAs(receiver.Established);
            await Assert.That(store.UnregisterReceiver("/path", receiver.Slot!))
                .IsSameReferenceAs(receiver.Established);
            store.RemoveEstablished("/path");
            await Assert.That(store.RegisterSender("/path", "/path", 1, Context()).Error).IsNull();
        }

        [Test]
        public async Task PathsAreCaseSensitive()
        {
            var store = new RendezvousStore();
            await Assert.That(store.RegisterSender("/Path", "/Path", 1, Context()).Error).IsNull();
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            await Assert.That(receiver.Established).IsNull();
        }
    }

    public class PipeFanOutTests
    {
        [Test]
        public async Task SlowReceiverAppliesBackpressureAsync()
        {
            var senderPipe = new Pipe(new PipeOptions(
                pauseWriterThreshold: 16, resumeWriterThreshold: 8));
            var fastPipe = new Pipe();
            var slowPipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
            var fanOut = PipeFanOut.RunAsync(
                senderPipe.Reader,
                new[]
                {
                    new FanOutReceiver(fastPipe.Writer, CancellationToken.None),
                    new FanOutReceiver(slowPipe.Writer, CancellationToken.None),
                },
                CancellationToken.None,
                _ => Task.CompletedTask);
            var chunk = new byte[64];
            Array.Fill(chunk, (byte)1);
            var senderWrite = senderPipe.Writer.WriteAsync(chunk).AsTask();
            // Slow receiver pipe is not being read: fan-out must not advance
            // past this chunk, so the sender writer itself stays blocked
            // (a buffering implementation would let it complete).
            var completed = await Task.WhenAny(fanOut, Task.Delay(300));
            await Assert.That(completed).IsNotSameReferenceAs(fanOut);
            await Assert.That(senderWrite.IsCompleted).IsFalse();
            var slowRead = await slowPipe.Reader.ReadAsync();
            await Assert.That(slowRead.Buffer.Length).IsEqualTo(64);
            slowPipe.Reader.AdvanceTo(slowRead.Buffer.End);
            await senderWrite;
            await senderPipe.Writer.CompleteAsync();
            await Assert.That(await fanOut).IsEqualTo(FanOutOutcome.Completed);
            var fastRead = await fastPipe.Reader.ReadAsync();
            await Assert.That(fastRead.Buffer.Length).IsEqualTo(64);
            fastPipe.Reader.AdvanceTo(fastRead.Buffer.End);
        }

        [Test]
        public async Task AbortedReceiverIsDroppedAsync()
        {
            var senderPipe = new Pipe();
            var goodPipe = new Pipe();
            using var abort = new CancellationTokenSource();
            var abortedCount = 0;
            var fanOut = PipeFanOut.RunAsync(
                senderPipe.Reader,
                new[]
                {
                    new FanOutReceiver(new Pipe().Writer, abort.Token),
                    new FanOutReceiver(goodPipe.Writer, CancellationToken.None),
                },
                CancellationToken.None,
                _ =>
                {
                    abortedCount++;
                    return Task.CompletedTask;
                });
            await senderPipe.Writer.WriteAsync(new byte[] { 1, 2, 3 });
            abort.Cancel();
            await senderPipe.Writer.WriteAsync(new byte[] { 4, 5 });
            await senderPipe.Writer.CompleteAsync();
            await Assert.That(await fanOut).IsEqualTo(FanOutOutcome.Completed);
            await Assert.That(abortedCount).IsEqualTo(1);
            var read = await goodPipe.Reader.ReadAsync();
            await Assert.That(read.Buffer.Length).IsEqualTo(5);
            goodPipe.Reader.AdvanceTo(read.Buffer.End);
        }
    }

    public class CliParserTests
    {
        [Test]
        public async Task Defaults()
        {
            await Assert.That(CliParser.TryParse(Array.Empty<string>(), out var options, out var error))
                .IsTrue().Because(error ?? string.Empty);
            await Assert.That(options.HttpPort).IsEqualTo(8080);
            await Assert.That(options.EnableHttps).IsFalse();
            await Assert.That(options.Host).IsNull();
        }

        [Test]
        public async Task ParsesUpstreamOptions()
        {
            await Assert.That(CliParser.TryParse(
                new[]
                {
                    "--host", "127.0.0.1", "--http-port=18080", "--enable-https",
                    "--https-port", "18443", "--key-path", "key.pem", "--crt-path=crt.pem",
                },
                out var options, out var error)).IsTrue().Because(error ?? string.Empty);
            await Assert.That(options.Host).IsEqualTo(IPAddress.Loopback);
            await Assert.That(options.HttpPort).IsEqualTo(18080);
            await Assert.That(options.EnableHttps).IsTrue();
            await Assert.That(options.HttpsPort).IsEqualTo(18443);
            await Assert.That(options.KeyPath).IsEqualTo("key.pem");
            await Assert.That(options.CrtPath).IsEqualTo("crt.pem");
        }

        [Test]
        public async Task ParsesSpaceSeparatedBooleanAndLocalhost()
        {
            await Assert.That(CliParser.TryParse(
                new[]
                {
                    "--host", "localhost", "--enable-https", "true",
                    "--https-port", "18443", "--key-path", "key.pem", "--crt-path", "crt.pem",
                },
                out var options, out var error)).IsTrue().Because(error ?? string.Empty);
            await Assert.That(options.HostIsLocalhost).IsTrue();
            await Assert.That(options.Host).IsNull();
            await Assert.That(options.EnableHttps).IsTrue();
            await Assert.That(CliParser.TryParse(
                new[] { "--enable-https", "false" }, out var disabled, out error)).IsTrue()
                .Because(error ?? string.Empty);
            await Assert.That(disabled.EnableHttps).IsFalse();
        }

        [Test]
        public async Task RejectsInvalidOptions()
        {
            foreach (var (args, expected) in new[]
            {
                (new[] { "--unknown" }, "Unknown option: --unknown"),
                (new[] { "--http-port", "abc" }, "--http-port requires a port number"),
                (new[] { "--http-port", "70000" }, "--http-port requires a port number"),
                (new[] { "--host", "not-an-ip" }, "--host requires a bind address"),
                (new[] { "--enable-https" }, "--https-port is required"),
                (new[] { "--enable-https", "--https-port", "8443" }, "--key-path is required"),
            })
            {
                await Assert.That(CliParser.TryParse(args, out _, out var error))
                    .IsFalse().Because(string.Join(' ', args));
                await Assert.That(error ?? string.Empty).Contains(expected).Because(string.Join(' ', args));
            }
        }
    }
}
