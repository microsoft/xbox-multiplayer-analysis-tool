// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Collections.Concurrent;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XMAT.Tests.Proxy.ResponseStreamingTests;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class RequestBreakpointTests
    {
        private static WebServiceProxyOptions Options(int port, BreakpointCoordinator queue, string log) =>
            new(CaptureGatewayConfiguration.Direct)
        {
            Port = port, ListenAddress = IPAddress.Loopback, DisableHttp3 = true,
            CurrentLogLevel = LogLevel.NONE, RequestBreakpoints = queue, LogFilePath = log,
        };

        private static HttpClient Client(int port, X509Certificate2 certificate) => new(new HttpClientHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => certificate != null && certificate.Equals(peer),
        });

        [Fact]
        public async Task OriginResponsePauseRequiresTheHostSentToTheSelectedVirtualHost()
        {
            await using var origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/virtual-host");
            string authority = new Uri(url).Authority;
            await using var queue = new BreakpointCoordinator(url, stage: BreakpointStage.OriginResponse);
            var proxy = new WebServiceProxy(applicationDiagnostics: false);
            int port = ProxyTestHarness.GetAvailableProxyPort();
            using var client = Client(port, null);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string log = Path.GetTempFileName();
            try
            {
                await proxy.StartProxyAsync(Options(port, queue, log), limit.Token);

                using var otherVirtualHost = new HttpRequestMessage(HttpMethod.Get, url);
                Assert.True(otherVirtualHost.Headers.TryAddWithoutValidation("Host", $"other.invalid:{origin.Port}"));
                using (var response = await client.SendAsync(otherVirtualHost, limit.Token))
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.Equal("origin-ok", await response.Content.ReadAsStringAsync(limit.Token));
                }
                Assert.Equal($"other.invalid:{origin.Port}", Assert.Single(origin.Requests).Headers["Host"]);
                Assert.Empty(queue.SnapshotPending());

                using var selectedVirtualHost = new HttpRequestMessage(HttpMethod.Get, url);
                Assert.True(selectedVirtualHost.Headers.TryAddWithoutValidation("Host", authority));
                Task<HttpResponseMessage> waiting = client.SendAsync(
                    selectedVirtualHost,
                    HttpCompletionOption.ResponseHeadersRead,
                    limit.Token);
                var pause = await queue.ReadNextAsync(limit.Token);
                Assert.Equal(2, origin.Requests.Count);
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(pause.Id, resume: true));
                using var resumed = await waiting;
                Assert.Equal("origin-ok", await resumed.Content.ReadAsStringAsync(limit.Token));
            }
            finally
            {
                await proxy.StopProxyAsync();
                File.Delete(log);
            }
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task ResumedBodylessOriginResponseRecordsOnlyItsWrittenRepresentationMetadata(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var origin = await LoopbackOrigin.StartAsync(
                context =>
                {
                    context.Response.ContentLength = 100;
                    context.Response.Headers["X-Synthetic-Origin"] = "head-response";
                    return Task.CompletedTask;
                },
                useTls: tls);
            string url = origin.Url("/bodyless");
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using var queue = new BreakpointCoordinator(url, stage: BreakpointStage.OriginResponse);
            var proxy = new WebServiceProxy(applicationDiagnostics: false)
            {
                InterceptedCertificateOverride = _ => certificate,
            };
            var written = new TaskCompletionSource<ServerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.BufferedOriginResponseWritten += (_, args) => written.TrySetResult(args.Response);
            int port = ProxyTestHarness.GetAvailableProxyPort();
            using var client = Client(port, certificate);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string log = Path.GetTempFileName();
            try
            {
                await proxy.StartProxyAsync(Options(port, queue, log), limit.Token);
                using var request = NewRequest(HttpMethod.Head, url, version);
                Task<HttpResponseMessage> waiting = client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    limit.Token);
                var pause = await queue.ReadNextAsync(limit.Token);
                Assert.Equal(0, pause.BodyBytes);
                Assert.Single(origin.Requests);
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(pause.Id, resume: true));

                using (var response = await waiting)
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.Equal(100, response.Content.Headers.ContentLength);
                    Assert.Empty(await response.Content.ReadAsByteArrayAsync(limit.Token));
                }

                ServerResponse captured = await written.Task.WaitAsync(limit.Token);
                Assert.Empty(captured.BodyBytes);
                Assert.Equal("100", captured.ContentHeaders.GetHeaderValuesAsString("Content-Length"));
                Assert.Equal("head-response", captured.Headers.GetHeaderValuesAsString("X-Synthetic-Origin"));
            }
            finally
            {
                await proxy.StopProxyAsync();
                File.Delete(log);
            }
        }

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
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(pause.Id, resume: true));
                using (var response = await waiting) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(BreakpointDecisionStatus.NotPending, queue.Decide(pause.Id, resume: true));
                Assert.Equal("synthetic-body"u8.ToArray(), origin.Requests.Last().Body);

                using var denied = NewRequest(HttpMethod.Post, url, version);
                var rejected = client.SendAsync(denied, limit.Token);
                var next = await queue.ReadNextAsync(limit.Token);
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(next.Id, resume: false));
                using (var response = await rejected) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                proxy.AutoResponder.Add(new AutoResponderRule(url, "*", 401, "", "", 0));
                using (var mock = NewRequest(HttpMethod.Get, url, version))
                using (var response = await client.SendAsync(mock, limit.Token))
                    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                proxy.WebRequestPolicyAsync = (_, _) => Task.FromResult(false);
                using var vetoed = NewRequest(HttpMethod.Post, url, version);
                vetoed.Content = DroppedRequests.EmptyBody();
                await DroppedRequests.AssertClosedWithoutReplyAsync(client.SendAsync(vetoed, limit.Token), version);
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
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(pause.Id, resume: true));
                using var resumed = await waiting;
                Assert.Equal(HttpStatusCode.Created, resumed.StatusCode);
                Assert.Equal(body, await resumed.Content.ReadAsStringAsync(limit.Token));
                Assert.Equal("mock", Assert.Single(resumed.Headers.GetValues("X-Sample")));

                using var second = NewRequest(HttpMethod.Post, url, version);
                var rejected = client.SendAsync(second, limit.Token);
                var next = await queue.ReadNextAsync(limit.Token);
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(next.Id, resume: false));
                using var aborted = await rejected;
                Assert.Equal(HttpStatusCode.Forbidden, aborted.StatusCode);
                Assert.False(aborted.Headers.Contains("X-Sample"));
                Assert.Empty(await aborted.Content.ReadAsByteArrayAsync(limit.Token));

                using var last = NewRequest(HttpMethod.Post, url, version);
                last.Content = DroppedRequests.EmptyBody();
                var stopping = client.SendAsync(last, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                var stale = await queue.ReadNextAsync(limit.Token);
                await proxy.StopProxyAsync().WaitAsync(limit.Token);
                await DroppedRequests.AssertClosedWithoutReplyAsync(stopping, version, proxyStopping: true);
                Assert.Equal(BreakpointDecisionStatus.RunEnded, queue.Decide(stale.Id, resume: true));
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

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task OriginPolicyRunsOnceBeforePauseAndOnlyTheWrittenReplyIsRecorded(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var origin = await LoopbackOrigin.StartAsync(useTls: tls);
            string url = origin.Url("/held");
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using var queue = new BreakpointCoordinator(url, capacity: 1, stage: BreakpointStage.OriginResponse);
            var proxy = new WebServiceProxy(applicationDiagnostics: false) { InterceptedCertificateOverride = _ => certificate };
            var policy = new ConcurrentQueue<int>();
            var written = new ConcurrentQueue<int>();
            var generated = new ConcurrentQueue<(int Request, ResponseInterventionKind Kind)>();
            bool veto = false;
            proxy.WebResponsePolicyAsync = (args, _) =>
            {
                if (!args.DeferCaptureUntilWrite) return Task.FromResult(true);
                policy.Enqueue(args.Request.RequestNumber);
                args.Response.BodyBytes = "after-policy"u8.ToArray();
                return Task.FromResult(!Volatile.Read(ref veto));
            };
            proxy.BufferedOriginResponseWritten += (_, args) => written.Enqueue(args.Request.RequestNumber);
            proxy.ReceivedWebResponse += (_, args) =>
            {
                if (args.ProxyGenerated && args.ResponseForwarded)
                    generated.Enqueue((args.Request.RequestNumber, args.CaptureIntervention.Kind));
            };
            int port = ProxyTestHarness.GetAvailableProxyPort();
            using var client = Client(port, certificate);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string log = Path.GetTempFileName();
            try
            {
                await proxy.StartProxyAsync(Options(port, queue, log), limit.Token);
                using var first = NewRequest(HttpMethod.Post, url, version);
                var waiting = client.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                var pause = await queue.ReadNextAsync(limit.Token);
                Assert.Single(origin.Requests);
                Assert.Equal(pause.RequestNumber, Assert.Single(policy));
                Assert.Equal("after-policy".Length, pause.BodyBytes);
                using (var other = NewRequest(HttpMethod.Post, origin.Url("/sibling"), version))
                using (var response = await client.SendAsync(other, limit.Token))
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using (var other = NewRequest(HttpMethod.Post, url, version))
                using (var response = await client.SendAsync(other, limit.Token))
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.False(waiting.IsCompleted);
                Assert.Empty(written);
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(pause.Id, resume: true));
                using (var response = await waiting)
                    Assert.Equal("after-policy", await response.Content.ReadAsStringAsync(limit.Token));

                using var second = NewRequest(HttpMethod.Post, url, version);
                var rejecting = client.SendAsync(second, limit.Token);
                var rejected = await queue.ReadNextAsync(limit.Token);
                Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(rejected.Id, resume: false));
                using (var response = await rejecting)
                {
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                    Assert.Empty(await response.Content.ReadAsByteArrayAsync(limit.Token));
                }

                Volatile.Write(ref veto, true);
                using var denied = NewRequest(HttpMethod.Post, url, version);
                // A bodyless POST can be retried by HttpClient when a veto closes HTTP/1 before headers.
                denied.Content = new StringContent("synthetic-veto");
                await DroppedRequests.AssertClosedWithoutReplyAsync(client.SendAsync(denied, limit.Token), version);
                Volatile.Write(ref veto, false);
                using var last = NewRequest(HttpMethod.Post, url, version);
                last.Content = DroppedRequests.EmptyBody();
                var stopping = client.SendAsync(last, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                var stale = await queue.ReadNextAsync(limit.Token);
                await proxy.StopProxyAsync().WaitAsync(limit.Token);
                await DroppedRequests.AssertClosedWithoutReplyAsync(stopping, version, proxyStopping: true);
                Assert.Equal(BreakpointDecisionStatus.RunEnded, queue.Decide(stale.Id, resume: true));
                Assert.Equal(0, queue.ActiveCount);
                Assert.Equal(6, origin.Requests.Count);
                Assert.Equal(5, policy.Count);
                Assert.Equal(5, policy.Distinct().Count());
                Assert.Equal(pause.RequestNumber, Assert.Single(written));
                Assert.Equal(2, generated.Count);
                Assert.Contains((rejected.RequestNumber, ResponseInterventionKind.BreakpointAborted), generated);
                Assert.Contains(generated, item => item.Kind == ResponseInterventionKind.BreakpointLimit);
            }
            finally { await proxy.StopProxyAsync(); File.Delete(log); }
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task StreamAtTheExactOriginBreakpointFlowsBeforeTheOriginFinishes(string route)
        {
            (Version version, bool tls) = Route(route);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var origin = await LoopbackOrigin.StartAsync(
                HoldingOrigin("text/event-stream", "data: first\n\n", "data: second\n\n", release.Task), useTls: tls);
            string url = origin.Url("/events");
            using var certificate = ProxyTestHarness.CreateCertificate();
            await using var queue = new BreakpointCoordinator(url, stage: BreakpointStage.OriginResponse);
            var proxy = new WebServiceProxy(applicationDiagnostics: false) { InterceptedCertificateOverride = _ => certificate };
            var written = new ConcurrentQueue<int>();
            proxy.BufferedOriginResponseWritten += (_, args) => written.Enqueue(args.Request.RequestNumber);
            int port = ProxyTestHarness.GetAvailableProxyPort();
            using var client = Client(port, certificate);
            string log = Path.GetTempFileName();
            try
            {
                await proxy.StartProxyAsync(Options(port, queue, log), CancellationToken.None);
                using var request = NewRequest(HttpMethod.Get, url, version);
                var (response, first) = await ReadFirstBytesAsync(client, request, "data: first");
                using (response)
                {
                    Assert.Contains("data: first", first);
                    Assert.Empty(queue.SnapshotPending());
                    release.TrySetResult();
                    Assert.Equal("data: first\n\ndata: second\n\n", first + await ReadToEndAsync(response));
                }
                await proxy.StopProxyAsync();
                Assert.Empty(written);
            }
            finally { release.TrySetResult(); await proxy.StopProxyAsync(); File.Delete(log); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExpiryDisconnectAndRestartCannotReleaseAPause(bool originResponse)
        {
            await using var origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/pause");
            var stage = originResponse ? BreakpointStage.OriginResponse : BreakpointStage.Request;
            await using var queue = new BreakpointCoordinator(url, maximumPause: TimeSpan.FromSeconds(2), stage: stage);
            var proxy = new WebServiceProxy(applicationDiagnostics: false);
            var written = new ConcurrentQueue<int>();
            proxy.BufferedOriginResponseWritten += (_, args) => written.Enqueue(args.Request.RequestNumber);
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
                        $"POST {url} HTTP/1.1\r\nHost: {new Uri(url).Authority}\r\nContent-Length: 0\r\n\r\n"), limit.Token);
                    var lost = await queue.ReadNextAsync(limit.Token);
                    disconnected.Client.LingerState = new LingerOption(true, 0);
                    disconnected.Close();
                    using var disconnectLimit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    while (queue.ActiveCount != 0) await Task.Delay(10, disconnectLimit.Token);
                    Assert.Equal(BreakpointDecisionStatus.NotPending, queue.Decide(lost.Id, resume: true));
                }
                var stopping = client.PostAsync(url, DroppedRequests.EmptyBody(), limit.Token);
                var stale = await queue.ReadNextAsync(limit.Token);
                await proxy.StopProxyAsync().WaitAsync(limit.Token);
                await DroppedRequests.AssertClosedWithoutReplyAsync(stopping);
                Assert.Equal(BreakpointDecisionStatus.RunEnded, queue.Decide(stale.Id, resume: true));
                Assert.Equal(originResponse ? 3 : 0, origin.Requests.Count);

                await using var fresh = new BreakpointCoordinator(url, stage: stage);
                await proxy.StartProxyAsync(Options(port, fresh, log), limit.Token);
                var secondRun = client.PostAsync(url, null, limit.Token);
                var current = await fresh.ReadNextAsync(limit.Token);
                Assert.Equal(BreakpointDecisionStatus.NotPending, fresh.Decide(stale.Id, resume: true));
                Assert.Equal(BreakpointDecisionStatus.Accepted, fresh.Decide(current.Id, resume: false));
                using var aborted = await secondRun;
                Assert.Equal(HttpStatusCode.Forbidden, aborted.StatusCode);
                Assert.Equal(originResponse ? 4 : 0, origin.Requests.Count);
                await proxy.StopProxyAsync().WaitAsync(limit.Token);
                Assert.Empty(written);
            }
            finally { await proxy.StopProxyAsync(); File.Delete(log); }
        }
    }
}
