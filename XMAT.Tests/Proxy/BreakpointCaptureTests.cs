// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.SharedInterfaces;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XMAT.Tests.Proxy.ResponseStreamingTests;

namespace XMAT.Tests.Proxy
{
    // A capture tab's breakpoints end to end (proxy, UI queue, operator) against a loopback origin of the test's own.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class BreakpointCaptureTests
    {
        private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task AStartThatCannotArmFailsBeforeItListens()
        {
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;

            await AssertArmRefusedAsync(capture);
            controller.ApplyBreakpointConfiguration(new(true, false, null));
            await AssertArmRefusedAsync(capture);

            // Refusing to arm leaves nothing behind: the same capture still starts, unarmed, on the loopback listener.
            await controller.StartProxyAsync(false);
            Assert.True(controller.IsRunning);
            Assert.Null(controller.Breakpoints.Operator);
            Assert.Equal(IPAddress.Loopback, capture.Proxy.ListenAddress);
        }

        [Fact]
        public async Task AnArmedStartNeedsTheProxyThatPauses()
        {
            var listener = new CaptureDeviceTestData.DeviceListener();
            var controller = new WebServiceDeviceCaptureController(
                "other proxy", DeviceType.GenericProxyDevice, false, new ProxyPortPool(), proxyFactory: () => listener)
            {
                Port = (ushort)ProxyTestHarness.GetAvailableProxyPort(),
            };
            controller.Initialize(deferPortAllocation: true);
            controller.ApplyBreakpointConfiguration(Pausing("http://127.0.0.1:9/never"));
            try
            {
                CapturePrerequisiteException refused = await Assert.ThrowsAsync<CapturePrerequisiteException>(
                    () => controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints));
                Assert.Equal(CaptureOperationFailure.BreakpointsUnavailable, refused.Failure);
                Assert.Equal(0, listener.StartCount);
                Assert.False(controller.IsRunning);
                Assert.Null(controller.Breakpoints.Operator);
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                    () => controller.StartProxyAsync(false, (CaptureStartIntent)7));
                Assert.Equal(0, listener.StartCount);
            }
            finally { await controller.CloseAsync(); }
        }

        [Fact]
        public async Task OnlyAnArmedStartPausesAndItsDecisionsEndWithIt()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/paused");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            controller.ApplyBreakpointConfiguration(Pausing(url));
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);

            // A start that does not ask to arm never pauses, even with pausing set up.
            await controller.StartProxyAsync(false);
            Assert.Equal(IPAddress.Loopback, capture.Proxy.ListenAddress);
            Assert.Null(controller.Breakpoints.Operator);
            Assert.Equal("origin-ok", await client.GetStringAsync(url, limit.Token));
            await controller.StopProxyAsync();

            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            Assert.Equal(IPAddress.Loopback, capture.Proxy.ListenAddress);
            BreakpointOperator run = controller.Breakpoints.Operator;
            Assert.NotNull(run);
            Assert.True(controller.Breakpoints.IsArmed);
            Assert.Equal($"127.0.0.1:{capture.Port}", controller.Breakpoints.ListeningEndpoint);
            Task<string> paused = client.GetStringAsync(url, limit.Token);
            BreakpointOperatorView view = await ViewAsync(controller, view => view.Pending.Count == 1);
            BreakpointPause pause = view.Pending[0];
            Assert.Single(origin.Requests);

            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, view.Generation, pause.Id));
            Assert.Equal("origin-ok", await paused);
            Assert.Equal(2, origin.Requests.Count);
            await controller.StopProxyAsync();
            AssertStoppedWithoutARun(capture);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, Decide(run, view.Generation, pause.Id));

            // The next armed start is another run, which the last run's decisions never reach.
            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator next = controller.Breakpoints.Operator;
            Assert.NotEqual(run.Generation, next.Generation);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, Decide(next, view.Generation, pause.Id));
        }

        [Theory]
        [InlineData("http11", false)]
        [InlineData("https11", false)]
        [InlineData("https2", false)]
        [InlineData("http11", true)]
        [InlineData("https11", true)]
        [InlineData("https2", true)]
        public async Task V2RequestAndActualResponsePauseOnceEachWithFreshIds(string route, bool mockResponse)
        {
            (Version version, bool tls) = Route(route);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: tls);
            string url = origin.Url("/chained?mode=full");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            BreakpointStage responseStage =
                mockResponse ? BreakpointStage.MockResponse : BreakpointStage.OriginResponse;
            int status = mockResponse ? 201 : 200;
            var spec = new BreakpointPlanSpec(
                1,
                BreakpointTargetScope.LoopbackOnly,
                new(
                    new(url, "POST", HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native),
                    BreakpointCheckpointFlags.Request |
                        (mockResponse
                            ? BreakpointCheckpointFlags.MockResponse
                            : BreakpointCheckpointFlags.ForwardedResponse),
                    new HashSet<int> { status }));
            OperationResult<BreakpointPlan> compiled = await new CompileBreakpointPlanOperation().ExecuteAsync(
                spec,
                OperationContext.None,
                CancellationToken.None);
            Assert.True(compiled.Succeeded);
            controller.ApplyBreakpointConfiguration(new(
                LocalTestCapture: true,
                PauseEnabled: true,
                Target: null,
                Plan: compiled.Value));
            if (mockResponse)
            {
                controller.AutoResponder.Add(new AutoResponderRule(url, "POST", status, "", "mock", 0));
            }
            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);

            using HttpRequestMessage message = NewRequest(HttpMethod.Post, url, version);
            message.Content = DroppedRequests.EmptyBody();
            Task<HttpResponseMessage> sending = client.SendAsync(message, limit.Token);
            BreakpointOperator run = controller.Breakpoints.Operator;
            BreakpointOperatorView requestView = await ViewAsync(
                controller,
                view => view.Pending.Count == 1 && view.Pending[0].Stage == BreakpointStage.Request);
            BreakpointPause requestPause = requestView.Pending[0];
            Assert.Equal(EgressProvenance.NotForwarded, requestPause.Provenance);
            Assert.Empty(origin.Requests);
            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, requestView.Generation, requestPause.Id));

            BreakpointOperatorView responseView = await ViewAsync(
                controller,
                view => view.Pending.Count == 1 && view.Pending[0].Stage == responseStage);
            BreakpointPause responsePause = responseView.Pending[0];
            Assert.NotEqual(requestPause.Id, responsePause.Id);
            Assert.Equal(
                mockResponse ? EgressProvenance.NotForwarded : EgressProvenance.Direct,
                responsePause.Provenance);
            Assert.False(sending.IsCompleted);
            Assert.Equal(mockResponse ? 0 : 1, origin.Requests.Count);
            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, responseView.Generation, responsePause.Id));

            using HttpResponseMessage response = await sending;
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Empty(run.Snapshot().Pending);
            Assert.Equal(mockResponse ? 0 : 1, origin.Requests.Count);
            await controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
        }

        [Theory]
        [InlineData("http11", "HEAD", 200)]
        [InlineData("http11", "GET", 204)]
        [InlineData("http11", "GET", 304)]
        [InlineData("https2", "HEAD", 200)]
        [InlineData("https2", "GET", 204)]
        [InlineData("https2", "GET", 304)]
        public async Task MatchedBodylessResponseScriptSeesTheOriginalEmptyBody(
            string route,
            string methodName,
            int status)
        {
            (Version version, bool tls) = Route(route);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(context =>
            {
                context.Response.StatusCode = status;
                return Task.CompletedTask;
            }, useTls: tls);
            string url = origin.Url("/bodyless-script");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(Pausing(url, BreakpointStage.OriginResponse));
            await capture.EnableResponseScriptAsync(
                "if (Params.Request.Method != \"CONNECT\") { " +
                "Params.Response.Headers[\"X-Script-Body-Length\"] = " +
                "Params.Response.BodyBytes.Length.ToString(); " +
                "Params.Response.BodyBytes = System.Text.Encoding.UTF8.GetBytes(\"scripted\"); }");
            await capture.Controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);
            using var request = NewRequest(new HttpMethod(methodName), url, version);
            Task<HttpResponseMessage> sending = client.SendAsync(request, limit.Token);
            BreakpointOperator run = capture.Controller.Breakpoints.Operator;
            BreakpointOperatorView view = await ViewAsync(
                capture.Controller,
                current => current.Pending.Count == 1 && current.Pending[0].Stage == BreakpointStage.OriginResponse);

            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, view.Generation, view.Pending[0].Id));
            using HttpResponseMessage response = await sending;
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("0", Assert.Single(response.Headers.GetValues("X-Script-Body-Length")));
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(limit.Token));
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            var row = new ProxyConnectionModel(capture.RowFor("/bodyless-script"));
            Assert.Empty(row.ResponseBody ?? Array.Empty<byte>());
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task V2FilteredOutResponseStillFinalizesTheCapture(string route)
        {
            (Version version, bool tls) = Route(route);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: tls);
            string url = origin.Url("/status-filter");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            var spec = new BreakpointPlanSpec(
                1,
                BreakpointTargetScope.LoopbackOnly,
                new(
                    new(url, "GET", HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native),
                    BreakpointCheckpointFlags.ForwardedResponse,
                    new HashSet<int> { 201 }));
            OperationResult<BreakpointPlan> compiled = await new CompileBreakpointPlanOperation().ExecuteAsync(
                spec,
                OperationContext.None,
                CancellationToken.None);
            Assert.True(compiled.Succeeded);
            capture.Controller.ApplyBreakpointConfiguration(new(
                LocalTestCapture: true,
                PauseEnabled: true,
                Target: null,
                Plan: compiled.Value));
            await capture.Controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator run = capture.Controller.Breakpoints.Operator;
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);
            using var request = NewRequest(HttpMethod.Get, url, version);
            using HttpResponseMessage response = await client.SendAsync(request, limit.Token);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(run.Snapshot().Pending);
            Assert.Single(origin.Requests);
            var row = new ProxyConnectionModel(capture.RowFor("/status-filter"));
            Assert.Equal("200", row.Status);
            Assert.True(row.HasRecordedResponseTimestamp);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
        }

        [Fact]
        public async Task AnyHttpOriginPlanMatchesRequestedOriginThroughGateway()
        {
            const string Url = "http://origin.invalid/chained?mode=full";
            await using var gateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(new(Status: 202, Reason: "Gateway", Body: "gateway"u8.ToArray())));
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                gateway.Url,
                GatewayAuthenticationKind.None,
                null,
                UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds,
                out UpstreamGatewayConfiguration upstream,
                out _));
            capture.Controller.SetGatewayConfiguration(upstream);
            var spec = new BreakpointPlanSpec(
                1,
                BreakpointTargetScope.AnyHttpOrigin,
                new(
                    new(Url, "POST", HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native),
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse,
                    new HashSet<int> { 202 }));
            OperationResult<BreakpointPlan> compiled = await new CompileBreakpointPlanOperation().ExecuteAsync(
                spec,
                OperationContext.None,
                CancellationToken.None);
            Assert.True(compiled.Succeeded);
            capture.Controller.ApplyBreakpointConfiguration(new(
                LocalTestCapture: true,
                PauseEnabled: true,
                Target: null,
                Plan: compiled.Value));
            await capture.Controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator run = capture.Controller.Breakpoints.Operator;
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);
            Task<HttpResponseMessage> sending = client.PostAsync(Url, DroppedRequests.EmptyBody(), limit.Token);

            BreakpointOperatorView requestView = await ViewAsync(
                capture.Controller,
                view => view.Pending.Count == 1 && view.Pending[0].Stage == BreakpointStage.Request);
            BreakpointPause requestPause = requestView.Pending[0];
            Assert.Equal(EgressProvenance.NotForwarded, requestPause.Provenance);
            Assert.Empty(gateway.Requests);
            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, requestView.Generation, requestPause.Id));

            BreakpointOperatorView responseView = await ViewAsync(
                capture.Controller,
                view => view.Pending.Count == 1 && view.Pending[0].Stage == BreakpointStage.OriginResponse);
            BreakpointPause responsePause = responseView.Pending[0];
            Assert.NotEqual(requestPause.Id, responsePause.Id);
            Assert.Equal(EgressProvenance.Upstream, responsePause.Provenance);
            Assert.Equal(Url, Assert.Single(gateway.Requests).Target);
            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, responseView.Generation, responsePause.Id));

            using HttpResponseMessage response = await sending;
            Assert.Equal((HttpStatusCode)202, response.StatusCode);
            Assert.Equal("gateway", await response.Content.ReadAsStringAsync(limit.Token));
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
        }

        [Fact]
        public async Task StoppingFirstRevokesTheRunThenEndsAFullQueueWithoutForwardingIt()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/held");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(Pausing(url));
            await capture.Controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator run = capture.Controller.Breakpoints.Operator;
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);
            Task<HttpResponseMessage>[] held = Enumerable.Range(0, BreakpointCoordinator.MaximumQueueCapacity)
                .Select(_ => client.PostAsync(url, DroppedRequests.EmptyBody(), limit.Token)).ToArray();
            BreakpointOperatorView shown = await ViewAsync(
                capture.Controller, view => view.Pending.Count == BreakpointCoordinator.MaximumQueueCapacity);

            // Read while the proxy is stopping: by then nobody sees the run or decides its pauses.
            BreakpointSettingsSnapshot whileStopping = null;
            var decided = BreakpointDecisionStatus.Accepted;
            capture.Proxy.ShutdownFaultInjection = () =>
            {
                whileStopping = capture.Controller.Breakpoints.Snapshot();
                decided = Decide(run, shown.Generation, shown.Pending[0].Id);
            };
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.NotNull(whileStopping);
            Assert.Null(whileStopping.Operator);
            Assert.False(whileStopping.IsArmed);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, decided);
            AssertStoppedWithoutARun(capture);
            foreach (Task<HttpResponseMessage> request in held)
            {
                await DroppedRequests.AssertClosedWithoutReplyAsync(request);
            }
            Assert.Empty(origin.Requests);

            // A stop is not a revocation: the rows of the requests that it closed do not say that breakpoints were revoked.
            IReadOnlyList<IDataRecord> rows = capture.RowsFor("/held");
            Assert.Equal(BreakpointCoordinator.MaximumQueueCapacity, rows.Count);
            Assert.DoesNotContain(
                rows, row => WebProxyCaptureSchema.ReadResponseIntervention(row) == ResponseIntervention.BreakpointRevoked);
        }

        [Theory]
        [InlineData("http11", nameof(BreakpointStage.Request))]
        [InlineData("https11", nameof(BreakpointStage.Request))]
        [InlineData("https2", nameof(BreakpointStage.Request))]
        [InlineData("http11", nameof(BreakpointStage.MockResponse))]
        [InlineData("https11", nameof(BreakpointStage.MockResponse))]
        [InlineData("https2", nameof(BreakpointStage.MockResponse))]
        [InlineData("http11", nameof(BreakpointStage.OriginResponse))]
        [InlineData("https11", nameof(BreakpointStage.OriginResponse))]
        [InlineData("https2", nameof(BreakpointStage.OriginResponse))]
        public async Task ARunWhosePausesCannotBeShownIsRevokedAndEveryMatchItClosesSaysSoOnItsRow(
            string route, string stageName)
        {
            (Version version, bool tls) = Route(route);
            BreakpointStage stage = Enum.Parse<BreakpointStage>(stageName);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: tls);
            string url = origin.Url("/unseen");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            BreakpointSettingsModel breakpoints = controller.Breakpoints;
            controller.ApplyBreakpointConfiguration(Pausing(url, stage));
            if (stage == BreakpointStage.MockResponse)
            {
                controller.AutoResponder.Add(new AutoResponderRule(url, "*", 200, "", "local reply", 0));
            }
            int failures = 0;

            // The pause cannot be shown, as with a view whose binding throws.
            breakpoints.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(BreakpointSettingsModel.View) && breakpoints.View?.Pending.Count > 0 &&
                    Interlocked.Increment(ref failures) == 1)
                {
                    throw new InvalidOperationException("The pause could not be shown.");
                }
            };
            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);

            await PostClosedWithoutReplyAsync(client, url, version, limit.Token);
            await WaitUntilAsync(() => breakpoints.IsRevoked);
            Assert.False(breakpoints.IsArmed);
            Assert.True(controller.IsRunning);

            // Later matches close too while the rest goes on; at the origin-response stage, after the origin got them.
            await PostClosedWithoutReplyAsync(client, url, version, limit.Token);
            using (HttpRequestMessage other = NewRequest(HttpMethod.Get, origin.Url("/other"), version))
            using (HttpResponseMessage reply = await client.SendAsync(other, limit.Token))
            {
                Assert.Equal("origin-ok", await reply.Content.ReadAsStringAsync(limit.Token));
            }
            string[] reached = stage == BreakpointStage.OriginResponse ? ["/unseen", "/unseen", "/other"] : ["/other"];
            Assert.Equal(reached, origin.Requests.Select(observed => observed.Path));
            Assert.Equal(1, failures);

            await controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            AssertStoppedWithoutARun(capture);
            Assert.False(breakpoints.IsRevoked);

            // The rows of the closed matches say why they have no response; the row of the forwarded request does not.
            IReadOnlyList<IDataRecord> closed = capture.RowsFor("/unseen");
            Assert.Equal(2, closed.Count);
            Assert.All(closed, row => Assert.Equal(
                ResponseIntervention.BreakpointRevoked, WebProxyCaptureSchema.ReadResponseIntervention(row)));
            Assert.Equal(ResponseIntervention.None, WebProxyCaptureSchema.ReadResponseIntervention(capture.RowFor("/other")));
        }

        [Fact]
        public async Task ARequestThatItsClientAbandonsWhilePausedEndsWithoutRevokingTheRun()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/abandoned");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            controller.ApplyBreakpointConfiguration(Pausing(url));
            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            using HttpClient client = capture.CreateClient();
            using var abandon = new CancellationTokenSource();
            Task<HttpResponseMessage> paused = client.PostAsync(url, DroppedRequests.EmptyBody(), abandon.Token);
            await ViewAsync(controller, view => view.Pending.Count == 1);

            await abandon.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => paused);
            await ViewAsync(controller, view => view.Pending.Count == 0);

            Assert.False(controller.Breakpoints.IsRevoked);
            Assert.True(controller.Breakpoints.IsArmed);
            Assert.Empty(origin.Requests);
            await controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            AssertStoppedWithoutARun(capture);
            Assert.NotEqual(
                ResponseIntervention.BreakpointRevoked,
                WebProxyCaptureSchema.ReadResponseIntervention(capture.RowFor("/abandoned")));
        }

        // The queue was closed, not revoked, so the run isn't marked revoked and the capture never says so as it stops.
        [Fact]
        public async Task AViewLostAsAStopClosesTheQueueLeavesTheRunToTheStop()
        {
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            controller.ApplyBreakpointConfiguration(Pausing("http://127.0.0.1:9/never"));
            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator run = controller.Breakpoints.Operator;
            object armed = typeof(WebServiceDeviceCaptureController)
                .GetField("_breakpointRun", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(controller);
            var queue = (BreakpointCoordinator)armed.GetType()
                .GetProperty("Queue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(armed);

            // As a stop does before it ends the run in the capture's settings: the queue admits no more pauses.
            Task drained = queue.StopAcceptingAndDrainAsync();
            controller.LoseBreakpointView(run.Generation, new InvalidOperationException("The view could not be shown."));

            Assert.False(queue.IsRevoked);
            Assert.False(controller.Breakpoints.IsRevoked);
            Assert.Same(run, controller.Breakpoints.Operator);
            await drained.WaitAsync(Budget);
            await controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            AssertStoppedWithoutARun(capture);
        }

        [Fact]
        public async Task AnObserverThatFailsAsARunEndsCannotKeepTheCaptureFromStoppingOrArmingAgain()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/observed");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            BreakpointSettingsModel breakpoints = controller.Breakpoints;
            controller.ApplyBreakpointConfiguration(Pausing(url));
            int failures = 0;
            breakpoints.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(BreakpointSettingsModel.Operator) && breakpoints.Operator == null)
                {
                    Interlocked.Increment(ref failures);
                    throw new InvalidOperationException("The end of the run could not be shown.");
                }
            };

            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            await controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            Assert.Equal(1, failures);
            AssertStoppedWithoutARun(capture);

            // Nothing of the failure is kept: the next armed start pauses and stops again.
            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator run = breakpoints.Operator;
            Assert.NotNull(run);
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);
            Task<string> paused = client.GetStringAsync(url, limit.Token);
            BreakpointOperatorView view = await ViewAsync(controller, view => view.Pending.Count == 1);
            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, view.Generation, view.Pending[0].Id));
            Assert.Equal("origin-ok", await paused);
            await controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            Assert.Equal(2, failures);
            AssertStoppedWithoutARun(capture);
        }

        [Fact]
        public async Task ACommittedConfigurationChangesTheCaptureEvenWhenAnObserverOfItFails()
        {
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            int revisions = 0;
            controller.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == WebServiceDeviceCaptureController.BreakpointConfigurationChanged)
                {
                    revisions++;
                }
            };
            controller.Breakpoints.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(BreakpointSettingsModel.Configuration))
                {
                    throw new InvalidOperationException("The configuration could not be shown.");
                }
            };
            BreakpointConfiguration pausing = Pausing("http://127.0.0.1:9/never");

            Assert.Throws<InvalidOperationException>(() => controller.ApplyBreakpointConfiguration(pausing));
            Assert.Same(pausing, controller.Breakpoints.Configuration);
            Assert.Equal(1, revisions);

            // An equal configuration changes nothing, so nobody hears of it.
            controller.ApplyBreakpointConfiguration(pausing with { });
            Assert.Same(pausing, controller.Breakpoints.Configuration);
            Assert.Equal(1, revisions);
        }

        [Fact]
        public async Task AnArmedStartThatFailsLeavesNoRunBehind()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/retry");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            controller.ApplyBreakpointConfiguration(Pausing(url));
            using (var occupied = new TcpListener(IPAddress.Loopback, capture.Port))
            {
                occupied.Start();
                await Assert.ThrowsAnyAsync<Exception>(
                    () => controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints));
                AssertStoppedWithoutARun(capture);
            }

            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator run = controller.Breakpoints.Operator;
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);
            Task<string> paused = client.GetStringAsync(url, limit.Token);
            BreakpointOperatorView view = await ViewAsync(controller, view => view.Pending.Count == 1);
            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, view.Generation, view.Pending[0].Id));
            Assert.Equal("origin-ok", await paused);
        }

        [Fact]
        public async Task APortChangeRestartsALocalTestCaptureUnarmedOnLoopback()
        {
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            controller.ApplyBreakpointConfiguration(Pausing("http://127.0.0.1:9/never"));
            controller.RestoreCurrentPort(false);
            var replacement = (ushort)ProxyTestHarness.GetAvailableProxyPort();
            await controller.QueuePortChangeAsync(replacement, () => Task.CompletedTask);

            await controller.ApplyPortChangeAsync("127.0.0.1", () => { }, manualUpdateConfirmed: true);

            Assert.True(controller.IsRunning);
            Assert.Equal(replacement, controller.Port);
            Assert.Equal(IPAddress.Loopback, capture.Proxy.ListenAddress);
            Assert.Null(controller.Breakpoints.Operator);
        }

        [Theory]
        [InlineData("http11", nameof(BreakpointStage.Request))]
        [InlineData("https11", nameof(BreakpointStage.Request))]
        [InlineData("https2", nameof(BreakpointStage.Request))]
        [InlineData("http11", nameof(BreakpointStage.MockResponse))]
        [InlineData("https11", nameof(BreakpointStage.MockResponse))]
        [InlineData("https2", nameof(BreakpointStage.MockResponse))]
        [InlineData("http11", nameof(BreakpointStage.OriginResponse))]
        [InlineData("https11", nameof(BreakpointStage.OriginResponse))]
        [InlineData("https2", nameof(BreakpointStage.OriginResponse))]
        public async Task EveryPauseNamesTheCaptureRowOfItsRequestWhileOtherRequestsGoOn(string route, string stageName)
        {
            (Version version, bool tls) = Route(route);
            BreakpointStage stage = Enum.Parse<BreakpointStage>(stageName);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: tls);
            string url = origin.Url("/paused");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            controller.ApplyBreakpointConfiguration(Pausing(url, stage));
            const string mocked = "local reply";
            if (stage == BreakpointStage.MockResponse)
            {
                controller.AutoResponder.Add(new AutoResponderRule(url, "*", 200, "", mocked, 0));
            }
            await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
            BreakpointOperator run = controller.Breakpoints.Operator;
            using HttpClient client = capture.CreateClient();
            using var limit = new CancellationTokenSource(Budget);

            using HttpRequestMessage request = NewRequest(HttpMethod.Get, url, version);
            Task<HttpResponseMessage> paused = client.SendAsync(request, limit.Token);
            BreakpointOperatorView view = await ViewAsync(controller, view => view.Pending.Count == 1);
            BreakpointPause pause = view.Pending[0];
            Assert.Equal(stage, pause.Stage);
            Assert.Equal(stage == BreakpointStage.OriginResponse ? 1 : 0, origin.Requests.Count);

            // The pause names the row that the capture shows for the paused request.
            ProxyConnectionModel row = null;
            await WaitUntilAsync(() => (row = controller.ProxyConnections.ByKey(pause.Row)) != null);
            Assert.Equal((long)pause.RequestNumber, row.RequestNumber);
            Assert.EndsWith("/paused", row.Path, StringComparison.Ordinal);

            // Another request goes on while it waits, over HTTP/2 on the same connection.
            using (HttpRequestMessage sibling = NewRequest(HttpMethod.Get, origin.Url("/sibling"), version))
            using (HttpResponseMessage reply = await client.SendAsync(sibling, limit.Token))
            {
                Assert.Equal(version, reply.Version);
                Assert.Equal("origin-ok", await reply.Content.ReadAsStringAsync(limit.Token));
            }
            Assert.False(paused.IsCompleted);

            Assert.Equal(BreakpointDecisionStatus.Accepted, Decide(run, view.Generation, pause.Id));
            using HttpResponseMessage resumed = await paused;
            Assert.Equal(
                stage == BreakpointStage.MockResponse ? mocked : "origin-ok",
                await resumed.Content.ReadAsStringAsync(limit.Token));
            string[] reached = stage switch
            {
                BreakpointStage.Request => ["/sibling", "/paused"],
                BreakpointStage.MockResponse => ["/sibling"],
                _ => ["/paused", "/sibling"],
            };
            Assert.Equal(reached, origin.Requests.Select(observed => observed.Path));
            await controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            AssertStoppedWithoutARun(capture);
        }

        [Fact]
        public async Task AStopThatBeginsAsTheProxyStartsLeavesNeitherAnArmedRunNorAReplayRoute()
        {
            using var started = new ManualResetEventSlim();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            WebServiceDeviceCaptureController controller = capture.Controller;
            BreakpointSettingsModel breakpoints = controller.Breakpoints;
            controller.ApplyBreakpointConfiguration(Pausing("http://127.0.0.1:9/never"));
            var armed = false;
            breakpoints.PropertyChanged += (_, _) => armed |= breakpoints.Operator != null || breakpoints.IsArmed;

            // An observer stops the capture after its proxy started and before its run is armed; the stop is held until the
            // start has returned, so the rest of the start runs while the stop is under way.
            Task stopping = null;
            controller.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(WebServiceDeviceCaptureController.IsRunning) && controller.IsRunning &&
                    stopping == null)
                {
                    capture.Proxy.RunCancellationToken.Register(() => started.Wait(Budget));
                    stopping = controller.StopProxyAsync();
                }
            };
            try
            {
                await controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints);
                Assert.NotNull(stopping);
                Assert.False(stopping.IsCompleted);
            }
            finally
            {
                started.Set();
            }
            await stopping.WaitAsync(LiveProxyCapture.StopBudget);

            Assert.False(armed);
            AssertStoppedWithoutARun(capture);
            Assert.False(controller.TryGetManagedReplayRoute(out _));
        }

        private static BreakpointConfiguration Pausing(string url, BreakpointStage stage = BreakpointStage.Request) =>
            new(true, true, BreakpointTarget.Create(url, stage, nameof(url)));

        private static BreakpointDecisionStatus Decide(BreakpointOperator run, long generation, Guid pause) =>
            BreakpointDecisionOperation.Decide(new(run, generation, pause, Resume: true), CancellationToken.None).Value;

        // A POST, which the client never retries on another connection, that the proxy closes without a response.
        private static async Task PostClosedWithoutReplyAsync(
            HttpClient client, string url, Version version, CancellationToken cancellation)
        {
            using HttpRequestMessage request = NewRequest(HttpMethod.Post, url, version);
            request.Content = DroppedRequests.EmptyBody();
            await DroppedRequests.AssertClosedWithoutReplyAsync(client.SendAsync(request, cancellation), version);
        }

        private static async Task AssertArmRefusedAsync(LiveProxyCapture capture)
        {
            CapturePrerequisiteException refused = await Assert.ThrowsAsync<CapturePrerequisiteException>(
                () => capture.Controller.StartProxyAsync(false, CaptureStartIntent.ArmBreakpoints));
            Assert.Equal(CaptureOperationFailure.BreakpointsUnavailable, refused.Failure);
            AssertStoppedWithoutARun(capture);
            Assert.False(capture.Proxy.IsProxyEnabled);
            IPGlobalProperties network = IPGlobalProperties.GetIPGlobalProperties();
            Assert.DoesNotContain(network.GetActiveTcpListeners(), endpoint => endpoint.Port == capture.Port);
            Assert.DoesNotContain(network.GetActiveUdpListeners(), endpoint => endpoint.Port == capture.Port);
        }

        private static void AssertStoppedWithoutARun(LiveProxyCapture capture)
        {
            Assert.False(capture.Controller.IsRunning);
            Assert.Null(capture.Controller.Breakpoints.Operator);
            Assert.False(capture.Controller.Breakpoints.IsArmed);
            Assert.Null(typeof(WebServiceDeviceCaptureController)
                .GetField("_breakpointRun", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(capture.Controller));
        }

        private static async Task<BreakpointOperatorView> ViewAsync(
            WebServiceDeviceCaptureController controller, Func<BreakpointOperatorView, bool> expected)
        {
            BreakpointOperatorView view = null;
            await WaitUntilAsync(() => (view = controller.Breakpoints.View) != null && expected(view));
            return view;
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(elapsed.Elapsed < Budget, "The breakpoints never reached the expected state.");
                await Task.Delay(10);
            }
        }
    }
}
