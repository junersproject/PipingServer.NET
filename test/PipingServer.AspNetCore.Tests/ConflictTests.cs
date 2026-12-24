using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PipingServer.AspNetCore.Tests
{
    [TestClass]
    public class ConflictTests
    {
        [TestMethod]
        public async Task AnotherSenderAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var senderSource = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/conflict");
                request.Content = new StringContent("hello");
                try
                {
                    using var response = await app.Client.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, senderSource.Token);
                    return await TestUtil.ReadStringAsync(response, senderSource.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or HttpRequestException)
                {
                    return null;
                }
            }, source.Token);
            await Task.Delay(300, source.Token);
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/conflict"))
            {
                request.Content = new StringContent("other");
                using var response = await app.Client.SendAsync(request, source.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] Another sender has been connected on '/conflict'.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            senderSource.Cancel();
            await sender;
        }

        [TestMethod]
        public async Task ReceiverLimitAndMismatchAsync()
        {
            await using var app = await TestApp.CreateAsync();
            using var source = TestUtil.Timeout();
            using var receiverSource = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
            var receiver = Task.Run(async () =>
            {
                try
                {
                    using var response = await app.Client.GetAsync(
                        "/limit?n=1", HttpCompletionOption.ResponseHeadersRead, receiverSource.Token);
                    return await TestUtil.ReadStringAsync(response, receiverSource.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or HttpRequestException)
                {
                    return null;
                }
            }, source.Token);
            await Task.Delay(300, source.Token);
            using (var response = await app.Client.GetAsync("/limit?n=1", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] The number of receivers has reached limits.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var response = await app.Client.GetAsync("/limit?n=2", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] The number of receivers should be 1 but 2.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/limit?n=2"))
            {
                request.Content = new StringContent("hello");
                using var response = await app.Client.SendAsync(request, source.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual("[ERROR] The number of receivers should be 1 but 2.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            receiverSource.Cancel();
            await receiver;
        }

        [TestMethod]
        public async Task EstablishedAlreadyAsync()
        {
            await using var app = await TestApp.CreateAsync(useKestrel: true);
            using var source = TestUtil.Timeout();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, "/established");
                request.Content = new GatedContent("hello ", "world", gate.Task);
                using var response = await app.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, source.Token);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            var receiver = Task.Run(async () =>
            {
                using var response = await app.Client.GetAsync(
                    "/established", HttpCompletionOption.ResponseHeadersRead, source.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                return await TestUtil.ReadStringAsync(response, source.Token);
            }, source.Token);
            await Task.Delay(500, source.Token);
            using (var response = await app.Client.GetAsync("/established", source.Token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual(
                    "[ERROR] Connection on '/established' has been established already.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            using (var request = new HttpRequestMessage(HttpMethod.Put, "/established"))
            {
                request.Content = new StringContent("other");
                using var response = await app.Client.SendAsync(request, source.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual(
                    "[ERROR] Connection on '/established' has been established already.\n",
                    await TestUtil.ReadStringAsync(response, source.Token));
            }
            gate.SetResult();
            Assert.AreEqual("hello world", await receiver);
            StringAssert.Contains(await sender, "[INFO] Sent successfully!\n");
        }
    }
}
