// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Collections.Concurrent;
using XMAT.DataAbstractionLayer;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XMAT.Tests.Proxy.ResponseStreamingTests;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class RequestBreakpointTests
    {
        private static WebServiceProxyOptions Options(int port, BreakpointCoordinator queue, string log) => new()
        {
            Port = port, ListenAddress = IPAddress.Loopback, DisableHttp3 = true,
            CurrentLogLevel = LogLevel.NONE, RequestBreakpoints = queue, LogFilePath = log,
        };

        private static HttpClient Client(int port, X509Certificate2 certificate) => new(new HttpClientHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => certificate != null && certificate.Equals(peer),
        });

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task OnlyForwardableMatchesPauseAndOnlyExplicitResumeReachesOrigin(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var origin = await LoopbackOrigin.StartAsync(useTls: tls);
            string url = origin.Url("/pause");
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using var queue = new BreakpointCoordinator(url, capacity: 1);
            var proxy = new WebServiceProxy(applicationDiagnostics: false) { InterceptedCertificateOverride = _ => certificate };
            int port = ProxyTestHarness.GetAvailableProxyPort();
            using var client = Client(port, certificate);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string log = Path.GetTempFileName();
            try
            {
                await proxy.StartProxyAsync(Options(port, queue, log), limit.Token);
                using var first = NewRequest(HttpMethod.Post, url, version);
                first.Content = new StringContent("synthetic-body");
                var waiting = client.SendAsync(first, limit.Token);
                var pause = await queue.ReadNextAsync(limit.Token);
                Assert.Empty(origin.Requests);
                using (var other = NewRequest(HttpMethod.Get, origin.Url("/other"), version))
                using (var response = await client.SendAsync(other, limit.Token))
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using (var saturated = NewRequest(HttpMethod.Get, url, version))
                using (var response = await client.SendAsync(saturated, limit.Token))
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Single(origin.Requests);
                Assert.True(queue.TryDecide(pause.Id, resume: true));
                using (var response = await waiting) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.False(queue.TryDecide(pause.Id, resume: true));
                Assert.Equal("synthetic-body"u8.ToArray(), origin.Requests.Last().Body);

                using var denied = NewRequest(HttpMethod.Post, url, version);
                var rejected = client.SendAsync(denied, limit.Token);
                var next = await queue.ReadNextAsync(limit.Token);
                Assert.True(queue.TryDecide(next.Id, resume: false));
                using (var response = await rejected) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                proxy.AutoResponder.Add(new AutoResponderRule(url, "*", 401, "", "", 0));
                using (var mock = NewRequest(HttpMethod.Get, url, version))
                using (var response = await client.SendAsync(mock, limit.Token))
                    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                proxy.WebRequestPolicyAsync = (_, _) => Task.FromResult(false);
                using var vetoed = NewRequest(HttpMethod.Post, url, version);
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.SendAsync(vetoed, limit.Token));
                Assert.Equal(0, queue.ActiveCount);
                Assert.Equal(2, origin.Requests.Count);
            }
            finally { await proxy.StopProxyAsync(); File.Delete(log); }
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task MockWaitsBeforeHeadersAndRecordsOnlyTheReplyWritten(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var origin = await LoopbackOrigin.StartAsync(useTls: tls);
            string url = origin.Url("/mock");
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using var queue = new BreakpointCoordinator(url, capacity: 1, stage: BreakpointStage.MockResponse);
            var proxy = new WebServiceProxy(applicationDiagnostics: false) { InterceptedCertificateOverride = _ => certificate };
            const string body = "local reply";
            var rule = new AutoResponderRule(url, "*", 201, "X-Sample: mock", body, 0);
            var committed = new ConcurrentQueue<(int Request, ResponseIntervention Outcome)>();
            proxy.ReceivedWebResponse += (_, e) =>
            {
                if (e.ProxyGenerated && e.ResponseForwarded)
                    committed.Enqueue((e.Request.RequestNumber, e.CaptureIntervention));
            };
            int port = ProxyTestHarness.GetAvailableProxyPort();
            using var client = Client(port, certificate);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string log = Path.GetTempFileName();
            try
            {
                await proxy.StartProxyAsync(Options(port, queue, log), limit.Token);
                proxy.AutoResponder.Add(rule);
                using var first = NewRequest(HttpMethod.Post, url, version);
                var waiting = client.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                var pause = await queue.ReadNextAsync(limit.Token);
                Assert.Equal(body.Length, pause.BodyBytes);
                using (var other = NewRequest(HttpMethod.Get, origin.Url("/other"), version))
                using (var passthrough = await client.SendAsync(other, limit.Token))
                    Assert.Equal(HttpStatusCode.OK, passthrough.StatusCode);
                using (var same = NewRequest(HttpMethod.Post, url, version))
                using (var saturated = await client.SendAsync(same, limit.Token))
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, saturated.StatusCode);
                Assert.False(waiting.IsCompleted);
                Assert.DoesNotContain(committed, entry => entry.Request == pause.RequestNumber);
                Assert.True(queue.TryDecide(pause.Id, resume: true));
                using var resumed = await waiting;
                Assert.Equal(HttpStatusCode.Created, resumed.StatusCode);
                Assert.Equal(body, await resumed.Content.ReadAsStringAsync(limit.Token));
                Assert.Equal("mock", Assert.Single(resumed.Headers.GetValues("X-Sample")));

                using var second = NewRequest(HttpMethod.Post, url, version);
                var rejected = client.SendAsync(second, limit.Token);
                var next = await queue.ReadNextAsync(limit.Token);
                Assert.True(queue.TryDecide(next.Id, resume: false));
                using var aborted = await rejected;
                Assert.Equal(HttpStatusCode.Forbidden, aborted.StatusCode);
                Assert.False(aborted.Headers.Contains("X-Sample"));
                Assert.Empty(await aborted.Content.ReadAsByteArrayAsync(limit.Token));

                using var last = NewRequest(HttpMethod.Post, url, version);
                var stopping = client.SendAsync(last, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                var stale = await queue.ReadNextAsync(limit.Token);
                await proxy.StopProxyAsync().WaitAsync(limit.Token);
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => stopping);
                Assert.False(queue.TryDecide(stale.Id, resume: true));
                Assert.Equal(0, queue.ActiveCount);
                Assert.Equal(3, committed.Count);
                Assert.Equal(ResponseIntervention.ForAutoResponder(rule.Id),
                    Assert.Single(committed, entry => entry.Request == pause.RequestNumber).Outcome);
                Assert.Equal(ResponseInterventionKind.BreakpointAborted,
                    Assert.Single(committed, entry => entry.Request == next.RequestNumber).Outcome.Kind);
                Assert.Contains(committed, entry => entry.Outcome.Kind == ResponseInterventionKind.BreakpointLimit);
                Assert.Single(origin.Requests);
            }
            finally { await proxy.StopProxyAsync(); File.Delete(log); }
        }

        [Fact]
        public async Task ExpiryDisconnectAndRestartCannotReleaseARequest()
        {
            await using var origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/pause");
            await using var queue = new BreakpointCoordinator(url, maximumPause: TimeSpan.FromSeconds(2));
            var proxy = new WebServiceProxy(applicationDiagnostics: false);
            int port = ProxyTestHarness.GetAvailableProxyPort();
            using var client = Client(port, null);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string log = Path.GetTempFileName();
            try
            {
                await proxy.StartProxyAsync(Options(port, queue, log), limit.Token);
                using var timeout = await client.PostAsync(url, null, limit.Token);
                Assert.Equal(HttpStatusCode.GatewayTimeout, timeout.StatusCode);
                using (var disconnected = new TcpClient())
                {
                    await disconnected.ConnectAsync(IPAddress.Loopback, port, limit.Token);
                    await disconnected.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                        $"POST {url} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 0\r\n\r\n"), limit.Token);
                    var lost = await queue.ReadNextAsync(limit.Token);
                    disconnected.Client.LingerState = new LingerOption(true, 0);
                    disconnected.Close();
                    using var disconnectLimit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    while (queue.ActiveCount != 0) await Task.Delay(10, disconnectLimit.Token);
                    Assert.False(queue.TryDecide(lost.Id, resume: true));
                }
                var stopping = client.PostAsync(url, null, limit.Token);
                var stale = await queue.ReadNextAsync(limit.Token);
                await proxy.StopProxyAsync().WaitAsync(limit.Token);
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => stopping);
                Assert.False(queue.TryDecide(stale.Id, resume: true));
                Assert.Empty(origin.Requests);

                await using var fresh = new BreakpointCoordinator(url);
                await proxy.StartProxyAsync(Options(port, fresh, log), limit.Token);
                var secondRun = client.PostAsync(url, null, limit.Token);
                var current = await fresh.ReadNextAsync(limit.Token);
                Assert.False(fresh.TryDecide(stale.Id, resume: true));
                Assert.True(fresh.TryDecide(current.Id, resume: false));
                using var aborted = await secondRun;
                Assert.Equal(HttpStatusCode.Forbidden, aborted.StatusCode);
                Assert.Empty(origin.Requests);
            }
            finally { await proxy.StopProxyAsync(); File.Delete(log); }
        }
    }
}
