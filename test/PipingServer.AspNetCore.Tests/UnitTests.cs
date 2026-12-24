using System;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PipingServer.AspNetCore.Internal;
using PipingServer.Tool;

namespace PipingServer.AspNetCore.Tests
{
    [TestClass]
    public class RendezvousStoreTests
    {
        static DefaultHttpContext Context() => new();

        [TestMethod]
        public void SenderThenReceiversEstablishes()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("/path", "/path", 2, Context());
            Assert.IsNull(sender.Error);
            Assert.IsNull(sender.Established);
            var first = store.RegisterReceiver("/path", "/path", 2, Context());
            Assert.IsNull(first.Established);
            Assert.IsNotNull(first.Sender);
            var second = store.RegisterReceiver("/path", "/path", 2, Context());
            Assert.IsNotNull(second.Established);
            Assert.AreEqual(2, second.Established!.Receivers.Length);
            // Established path rejects newcomers until removed.
            Assert.IsNotNull(store.RegisterReceiver("/path", "/path", 2, Context()).Error);
            Assert.IsNotNull(store.RegisterSender("/path", "/path", 2, Context()).Error);
            store.RemoveEstablished("/path");
            Assert.IsNull(store.RegisterSender("/path", "/path", 1, Context()).Error);
        }

        [TestMethod]
        public void ReceiversThenSenderEstablishes()
        {
            var store = new RendezvousStore();
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            Assert.IsNull(receiver.Sender);
            var sender = store.RegisterSender("/path", "/path", 1, Context());
            Assert.IsNotNull(sender.Established);
            Assert.AreEqual(1, sender.Slot!.ReceiversAtRegistration);
        }

        [TestMethod]
        public void ConflictsAreRejected()
        {
            var store = new RendezvousStore();
            Assert.IsNull(store.RegisterSender("/path", "/path", 2, Context()).Error);
            StringAssert.Contains(
                store.RegisterSender("/path", "/path", 2, Context()).Error ?? string.Empty, "Another sender");
            StringAssert.Contains(
                store.RegisterReceiver("/path", "/path", 3, Context()).Error ?? string.Empty,
                "should be 2 but 3");
            Assert.IsNull(store.RegisterReceiver("/path", "/path", 2, Context()).Error);
            Assert.IsNull(store.RegisterReceiver("/path", "/path", 2, Context()).Error);
        }

        [TestMethod]
        public void ReceiverLimitIsRejected()
        {
            var store = new RendezvousStore();
            Assert.IsNull(store.RegisterReceiver("/path", "/path", 1, Context()).Error);
            StringAssert.Contains(
                store.RegisterReceiver("/path", "/path", 1, Context()).Error ?? string.Empty,
                "reached limits");
            StringAssert.Contains(
                store.RegisterSender("/path", "/path", 2, Context()).Error ?? string.Empty,
                "should be 1 but 2");
        }

        [TestMethod]
        public void UnregisterFreesPath()
        {
            var store = new RendezvousStore();
            var sender = store.RegisterSender("/path", "/path", 1, Context());
            store.UnregisterSender("/path", sender.Slot!);
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            Assert.IsNull(receiver.Error);
            store.UnregisterReceiver("/path", receiver.Slot!);
            // A fresh rendezvous with a different n is possible again.
            Assert.IsNull(store.RegisterSender("/path", "/path", 3, Context()).Error);
        }

        [TestMethod]
        public void UnregisterAfterEstablishmentReturnsPipe()
        {
            // Establishment racing a disconnect/timeout must hand the pipe
            // back so cleanup runs instead of leaking the path.
            var store = new RendezvousStore();
            var sender = store.RegisterSender("/path", "/path", 1, Context());
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            Assert.IsNotNull(receiver.Established);
            Assert.AreSame(receiver.Established, store.UnregisterSender("/path", sender.Slot!));
            Assert.AreSame(receiver.Established, store.UnregisterReceiver("/path", receiver.Slot!));
            store.RemoveEstablished("/path");
            Assert.IsNull(store.RegisterSender("/path", "/path", 1, Context()).Error);
        }

        [TestMethod]
        public void PathsAreCaseSensitive()
        {
            var store = new RendezvousStore();
            Assert.IsNull(store.RegisterSender("/Path", "/Path", 1, Context()).Error);
            var receiver = store.RegisterReceiver("/path", "/path", 1, Context());
            Assert.IsNull(receiver.Established);
        }
    }

    [TestClass]
    public class PipeFanOutTests
    {
        [TestMethod]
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
            Assert.AreNotSame(fanOut, completed);
            Assert.IsFalse(senderWrite.IsCompleted);
            var slowRead = await slowPipe.Reader.ReadAsync();
            Assert.AreEqual(64, slowRead.Buffer.Length);
            slowPipe.Reader.AdvanceTo(slowRead.Buffer.End);
            await senderWrite;
            await senderPipe.Writer.CompleteAsync();
            Assert.AreEqual(FanOutOutcome.Completed, await fanOut);
            var fastRead = await fastPipe.Reader.ReadAsync();
            Assert.AreEqual(64, fastRead.Buffer.Length);
            fastPipe.Reader.AdvanceTo(fastRead.Buffer.End);
        }

        [TestMethod]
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
            Assert.AreEqual(FanOutOutcome.Completed, await fanOut);
            Assert.AreEqual(1, abortedCount);
            var read = await goodPipe.Reader.ReadAsync();
            Assert.AreEqual(5, read.Buffer.Length);
            goodPipe.Reader.AdvanceTo(read.Buffer.End);
        }
    }

    [TestClass]
    public class CliParserTests
    {
        [TestMethod]
        public void Defaults()
        {
            Assert.IsTrue(CliParser.TryParse(Array.Empty<string>(), out var options, out var error), error);
            Assert.AreEqual(8080, options.HttpPort);
            Assert.IsFalse(options.EnableHttps);
            Assert.IsNull(options.Host);
        }

        [TestMethod]
        public void ParsesUpstreamOptions()
        {
            Assert.IsTrue(CliParser.TryParse(
                new[]
                {
                    "--host", "127.0.0.1", "--http-port=18080", "--enable-https",
                    "--https-port", "18443", "--key-path", "key.pem", "--crt-path=crt.pem",
                },
                out var options, out var error), error);
            Assert.AreEqual(IPAddress.Loopback, options.Host);
            Assert.AreEqual(18080, options.HttpPort);
            Assert.IsTrue(options.EnableHttps);
            Assert.AreEqual(18443, options.HttpsPort);
            Assert.AreEqual("key.pem", options.KeyPath);
            Assert.AreEqual("crt.pem", options.CrtPath);
        }

        [TestMethod]
        public void ParsesSpaceSeparatedBooleanAndLocalhost()
        {
            Assert.IsTrue(CliParser.TryParse(
                new[]
                {
                    "--host", "localhost", "--enable-https", "true",
                    "--https-port", "18443", "--key-path", "key.pem", "--crt-path", "crt.pem",
                },
                out var options, out var error), error);
            Assert.IsTrue(options.HostIsLocalhost);
            Assert.IsNull(options.Host);
            Assert.IsTrue(options.EnableHttps);
            Assert.IsTrue(CliParser.TryParse(
                new[] { "--enable-https", "false" }, out var disabled, out error), error);
            Assert.IsFalse(disabled.EnableHttps);
        }

        [TestMethod]
        public void RejectsInvalidOptions()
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
                Assert.IsFalse(CliParser.TryParse(args, out _, out var error), string.Join(' ', args));
                StringAssert.Contains(error ?? string.Empty, expected, string.Join(' ', args));
            }
        }
    }
}
