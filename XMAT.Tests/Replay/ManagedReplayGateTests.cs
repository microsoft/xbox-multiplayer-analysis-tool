// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    // Managed replay gates end to end: an ended route reaches nothing, sends open no TCP connection, a port change
    // publishes the new port, policy, scripts, AutoResponder and shaping apply as to a device, only the verdict refuses,
    // CONNECT and upgrades never travel a route, and concurrent sends keep their correlation. Nothing leaves the machine.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ManagedReplayGateTests
    {
        // The ended route's lease reaches nothing, not even a listener on the port the capture gave up: a run refuses the
        // lease before making a sender, an admitted send fails with the route's code, and nothing goes direct.
        [Fact]
        public async Task AfterACaptureStops_ItsLease_ReachesNoListenerThatTakesItsPort_AndNothingGoesDirect()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            Assert.Equal($"http://127.0.0.1:{capture.Port}", lease.Proxy.ToString());

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            await using var replacement = new ReplacementListener(capture.Port);
            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(GateCapture.Draft("/after-stop"), lease),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            ReplayExchange admitted = await GateCapture.SendAdmittedAsync(lease, GateCapture.Draft("/after-stop"));

            Assert.False(lease.IsCurrent);
            Assert.Equal(
                (OperationOutcome.InvalidInput, ReplayOperation.ManagedRouteInvalidCode),
                (run.Outcome, Assert.Single(run.Diagnostics).Code));
            Assert.Equal(
                (ReplayOutcome.Failed, ReplayOperation.ManagedRouteClosedCode),
                (admitted.Outcome, admitted.Code));
            Assert.Equal((0, 0, 0), (origin.Requests, senders.Direct, senders.Own));
            Assert.Equal((0, 0L), (replacement.Connections, replacement.Bytes));
        }

        // The throwing callback ends nothing early: the stop goes on and ends the capture, and the route is gone.
        [Fact]
        public async Task AStop_StillEndsTheCapture_WhenALeasesCancellationCallbackThrows()
        {
            var origin = GateOrigin.Answering();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            using CancellationTokenRegistration throwing =
                lease.CancellationToken.Register(() => throw new InvalidOperationException("A callback failed."));

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.Equal((false, true), (lease.IsCurrent, lease.CancellationToken.IsCancellationRequested));
            Assert.False(capture.Controller.IsRunning);
            Assert.Equal(ProxyState.Stopped, capture.Proxy.State);
            Assert.False(capture.Controller.TryGetManagedReplayRoute(out _));
            Assert.Null(capture.Controller.AcquireManagedReplayRoute());
        }

        // The old route ends: a run refuses its lease and an admitted send fails with the route's code. Neither, nor the
        // new route's send, reaches a listener that another program starts on the old port; nothing goes direct.
        [Fact]
        public async Task AfterAPortChange_TheOldLease_ReachesNoListenerOnTheOldPort_AndNeitherDoesTheNewRoute()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease previous = capture.Controller.AcquireManagedReplayRoute();

            int port = await GateCapture.ChangePortAsync(capture);
            await using var replacement = new ReplacementListener(capture.Port);
            using ManagedReplayRouteLease current = capture.Controller.AcquireManagedReplayRoute();
            OperationResult<ReplayResult> stale = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(GateCapture.Draft("/old-route"), previous),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            ReplayExchange admitted = await GateCapture.SendAdmittedAsync(previous, GateCapture.Draft("/old-route"));
            ReplayItemResult sent = await GateCapture.SendAsync(senders.Operation(), current, GateCapture.Draft("/new-route"));
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.NotEqual((int)capture.Port, port);
            Assert.Equal(
                (OperationOutcome.InvalidInput, ReplayOperation.ManagedRouteInvalidCode),
                (stale.Outcome, Assert.Single(stale.Diagnostics).Code));
            Assert.Equal(
                (ReplayOutcome.Failed, ReplayOperation.ManagedRouteClosedCode),
                (admitted.Outcome, admitted.Code));
            Assert.Equal((ReplayOutcome.Completed, 200), (sent.Outcome, sent.StatusCode));
            Assert.Equal(
                new ManagedReplayProvenance(Assert.NotNull(sent.ManagedSendId), 0),
                WebProxyCaptureSchema.ReadManagedReplay(capture.RowFor("/new-route")));
            Assert.Empty(capture.RowsFor("/old-route"));
            Assert.Equal((1, 0), (origin.Requests, senders.Direct));
            Assert.Equal((0, 0L), (replacement.Connections, replacement.Bytes));
        }

        // A connection that the capture opens as its route ends is aborted at once: the run is cancelled, never direct, an
        // admitted send fails with the route's code, and nothing arrives. A test opener ends the route inside the opening.
        [Fact]
        public async Task ARouteThatEndsWhileAHopsConnectionOpens_FailsClosed_AndNothingReachesThePortItNames()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await using var replacement = new ReplacementListener(0);
            Assert.True(ReplayProxy.TryParse($"http://127.0.0.1:{replacement.Port}", out ReplayProxy named));
            Guid runId = capture.Proxy.RunId;
            int opened = 0;
            ManagedReplayRouteState Racing()
            {
                ManagedReplayRouteState route = null;
                route = new ManagedReplayRouteState(Guid.NewGuid(), runId, named, (hop, client, _) =>
                {
                    Interlocked.Increment(ref opened);
                    route.Invalidate();
                    return ValueTask.FromResult<ManagedReplayStream>(
                        capture.Proxy.OpenManagedConnection(runId, hop, client ?? ManagedReplayClients.Current));
                });
                return route;
            }

            using ManagedReplayRouteLease raced = Racing().Acquire();
            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(GateCapture.Draft("/raced"), raced),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            using ManagedReplayRouteLease racedAdmitted = Racing().Acquire();
            ReplayExchange admitted = await GateCapture.SendAdmittedAsync(racedAdmitted, GateCapture.Draft("/raced"));
            await GateCapture.UntilAsync(() => capture.Proxy.ManagedConnections.ActiveCount == 0);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.Equal(OperationOutcome.Cancelled, run.Outcome);
            Assert.Equal(
                (ReplayOutcome.Failed, ReplayOperation.ManagedRouteClosedCode, (string)null),
                (admitted.Outcome, admitted.Code, admitted.ManagedRefusal));
            Assert.Equal((2, false, false), (opened, raced.IsCurrent, racedAdmitted.IsCurrent));
            Assert.Empty(capture.RowsFor("/raced"));
            Assert.Equal((0, 0), (origin.Requests, senders.Direct));
            Assert.Equal((0, 0L), (replacement.Connections, replacement.Bytes));
        }

        // The proxy announces each pipeline connection (ReceivedInitialConnection) with the client's TCP endpoint, as a
        // device's request shows; the managed send's has none, and no TCP connection arrives while it is sent.
        [Fact]
        public async Task AManagedSend_MakesNoTcpConnectionToTheCapturesListener()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            var connections = new ConcurrentQueue<IPEndPoint>();
            capture.Proxy.ReceivedInitialConnection += (_, connection) =>
                connections.Enqueue(connection.ProcessContext?.ClientEndPoint);
            using (HttpClient device = capture.CreateClient())
            {
                Assert.Equal(
                    "managed",
                    await device.GetStringAsync(GateCapture.OriginUrl + "/device").WaitAsync(GateCapture.Wait));
            }

            IPEndPoint[] before = connections.ToArray();
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            ReplayItemResult item = await GateCapture.SendAsync(senders.Operation(), lease, GateCapture.Draft("/managed"));
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            IPEndPoint[] after = connections.ToArray();
            Assert.Contains(before, endpoint => endpoint != null && IPAddress.IsLoopback(endpoint.Address));
            Assert.Equal((ReplayOutcome.Completed, 200), (item.Outcome, item.StatusCode));
            Assert.Equal(before.Length + 1, after.Length);
            Assert.Null(after[^1]);
            Assert.Equal(before.Count(endpoint => endpoint != null), after.Count(endpoint => endpoint != null));
            Assert.Equal(
                new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0),
                WebProxyCaptureSchema.ReadManagedReplay(capture.RowFor("/managed")));
            Assert.Equal((2, 0), (origin.Requests, senders.Direct));
            Assert.Empty(capture.Warnings);
        }

        // A later lease, the descriptor and the broker's listed and granted route name the new port, under the new run.
        [Fact]
        public async Task AfterAPortChange_NewLeasesTheDescriptorAndTheBroker_NameTheNewPort_AndTheOldLeaseEnded()
        {
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, GateOrigin.Answering().Handler);
            await using GateBroker broker = GateBroker.ForCapture(capture.Controller);
            using ManagedReplayRouteLease previous = capture.Controller.AcquireManagedReplayRoute();

            int port = await GateCapture.ChangePortAsync(capture);
            using ManagedReplayRouteLease current = capture.Controller.AcquireManagedReplayRoute();
            Assert.True(capture.Controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor descriptor));
            ManagedReplayRouteInfo listed = Assert.Single(
                await ManagedReplayRouteClient.ListAsync(broker.Instances, broker.InstanceId, CancellationToken.None)
                    .WaitAsync(GateCapture.Wait));
            using ManagedReplayRouteSession session = await broker.AcquireSessionAsync(current.CaptureId);

            string proxy = $"http://127.0.0.1:{port}";
            Assert.Equal((false, true), (previous.IsCurrent, current.IsCurrent));
            Assert.NotEqual(previous.RunId, current.RunId);
            Assert.Equal((previous.CaptureId, port), (current.CaptureId, capture.Proxy.ListenPort));
            Assert.Equal((proxy, capture.Proxy.RunId), (current.Proxy.ToString(), current.RunId));
            Assert.Equal((current.CaptureId, current.RunId, proxy), (descriptor.CaptureId, descriptor.RunId, descriptor.ProxyUrl));
            Assert.Equal((current.CaptureId, current.RunId, proxy), (listed.CaptureId, listed.RunId, listed.ProxyUrl));
            Assert.Equal((current.RunId, proxy), (session.Lease.RunId, session.Lease.Proxy.ToString()));
        }

        // Refused after the capture's policy, before any answer or forward: another port, Host or method is changed, a
        // target that is no loopback-IP HTTP origin is out of scope, and the own listener is a loop. The row says why
        // (403 Managed Replay Refused, or 508); the replay reports the refusal, never a response; the origin gets nothing.
        [Theory]
        [InlineData("Params.Request.Path = \"http://127.0.0.1:10/rewritten\";", "changed")]
        [InlineData("Params.Request.Headers[\"Host\"] = \"127.0.0.1:10\";", "changed")]
        [InlineData("Params.Request.Method = \"DELETE\";", "changed")]
        [InlineData("Params.Request.Path = \"http://example.test/rewritten\";", "scope")]
        [InlineData("Params.Request.Path = \"http://127.0.0.1:{port}/rewritten\";", "loop")]
        public async Task ARequestScriptThatChangesAManagedHop_IsRefusedAfterThePolicy_OnTheHopsRow_AndNothingIsPassedOn(
            string script, string refusal)
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await GateCapture.EnableRequestScriptAsync(
                capture,
                script.Replace("{port}", capture.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            ReplayItemResult item = await GateCapture.SendAsync(senders.Operation(), lease, GateCapture.Draft("/rewritten"));
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            bool loop = refusal == "loop";
            IDataRecord row = capture.RowFor("/rewritten");
            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, refusal, 0L),
                (item.Outcome, item.StatusCode, item.Code, item.ManagedRefusal, item.ResponseBytes));
            Assert.Equal(loop ? "508" : "403", new ProxyConnectionModel(row).Status);
            Assert.Equal(
                loop ? ResponseIntervention.ProxyGenerated : ResponseIntervention.ManagedReplayRefused,
                WebProxyCaptureSchema.ReadResponseIntervention(row));
            Assert.Equal(
                new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0),
                WebProxyCaptureSchema.ReadManagedReplay(row));
            Assert.Equal((0, 0), (origin.Requests, senders.Direct));
        }

        // The target that the policy left is checked before any rule answers, so a script-moved hop is refused, as is an
        // unreadable request before any policy; an approved hop is answered as a device's, its row also naming its send.
        [Fact]
        public async Task ABroadAutoResponderRule_CannotMaskARefusedManagedHop_AndAnswersAnApprovedOneAsADevicesRequest()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            var everything = new AutoResponderRule(
                ".*", "*", 200, string.Empty, "masked", 0, matchMode: AutoResponderMatchMode.Regex);
            capture.Controller.AutoResponder.Add(everything);
            await GateCapture.EnableRequestScriptAsync(
                capture,
                "if (Params.Request.Path.EndsWith(\"/moved\")) { Params.Request.Path = \"http://127.0.0.1:10/moved\"; }");
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            ReplayOperation operation = senders.Operation();
            RequestReplayDraft oversized = GateCapture.Draft("/oversized");
            oversized.HeadersText = "X-Oversized: " + new string('a', 40 * 1024);

            ReplayItemResult moved = await GateCapture.SendAsync(operation, lease, GateCapture.Draft("/moved"));
            ReplayItemResult unread = await GateCapture.SendAsync(operation, lease, oversized);
            ReplayItemResult approved = await GateCapture.SendAsync(operation, lease, GateCapture.Draft("/approved"));
            string device;
            using (HttpClient client = capture.CreateClient())
            {
                device = await client.GetStringAsync(GateCapture.OriginUrl + "/device").WaitAsync(GateCapture.Wait);
            }

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, "changed", 0L),
                (moved.Outcome, moved.StatusCode, moved.Code, moved.ManagedRefusal, moved.ResponseBytes));
            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, "rejected", 0L),
                (unread.Outcome, unread.StatusCode, unread.Code, unread.ManagedRefusal, unread.ResponseBytes));
            Assert.Equal(
                (ReplayOutcome.Completed, 200, (string)null, (string)null, 6L),
                (approved.Outcome, approved.StatusCode, approved.Code, approved.ManagedRefusal, approved.ResponseBytes));
            Assert.Equal("masked", device);

            IDataRecord movedRow = capture.RowFor("/moved");
            Assert.Equal(
                ("403", ResponseIntervention.ManagedReplayRefused),
                (new ProxyConnectionModel(movedRow).Status, WebProxyCaptureSchema.ReadResponseIntervention(movedRow)));
            Assert.Equal(
                new ManagedReplayProvenance(Assert.NotNull(moved.ManagedSendId), 0),
                WebProxyCaptureSchema.ReadManagedReplay(movedRow));
            Assert.Empty(capture.RowsFor("/oversized"));

            IDataRecord approvedRow = capture.RowFor("/approved");
            IDataRecord deviceRow = capture.RowFor("/device");
            foreach (IDataRecord answered in new[] { approvedRow, deviceRow })
            {
                Assert.Equal(
                    ("200", ResponseIntervention.ForAutoResponder(everything.Id)),
                    (new ProxyConnectionModel(answered).Status, WebProxyCaptureSchema.ReadResponseIntervention(answered)));
            }

            Assert.Equal(
                new ManagedReplayProvenance(Assert.NotNull(approved.ManagedSendId), 0),
                WebProxyCaptureSchema.ReadManagedReplay(approvedRow));
            Assert.Null(WebProxyCaptureSchema.ReadManagedReplay(deviceRow));
            ClientProcessInfo process = new ProxyConnectionModel(approvedRow).ClientProcess;
            Assert.Equal((ClientProcessStatus.Local, Environment.ProcessId), (process.Status, process.ProcessId));
            Assert.Equal((0, 0), (origin.Requests, senders.Direct));
        }

        // An origin's 403, even in the refusal's words, is a response and can match a recorded 403; the capture's own 403
        // for a changed hop is a refusal, never compared with the recorded response. The rows show the difference.
        [Fact]
        public async Task AnOrigins403_IsItsResponse_EvenInTheRefusalsWords_AndOnlyTheCapturesVerdictRefuses()
        {
            const string Recorded = "HTTP/1.1 403 Managed Replay Refused\r\nContent-Length: 0\r\n";
            var origin = new GateOrigin((arrival, _) => Task.FromResult(arrival.Url.AbsolutePath == "/imitated"
                ? GateOrigin.Response(HttpStatusCode.Forbidden, string.Empty, "Managed Replay Refused")
                : GateOrigin.Response(HttpStatusCode.Forbidden, string.Empty)));
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await GateCapture.EnableRequestScriptAsync(
                capture, "if (Params.Request.Path.EndsWith(\"/refused\")) { Params.Request.Method = \"DELETE\"; }");
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            ProxyConnectionModel[] captured = new[] { "/forbidden", "/imitated", "/refused" }
                .Select((path, index) => GateCapture.Captured(index + 1, path, status: "403", response: Recorded))
                .ToArray();
            var exchanges = new GateExchanges();

            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(ReplaySource.FromCaptures(captured), lease, new ReplayOptions(Verify: true), exchanges),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult forbidden = Assert.Single(run.Value.Items, item => item.SourceIndex == 0);
            ReplayItemResult imitated = Assert.Single(run.Value.Items, item => item.SourceIndex == 1);
            ReplayItemResult refused = Assert.Single(run.Value.Items, item => item.SourceIndex == 2);
            foreach (ReplayItemResult response in new[] { forbidden, imitated })
            {
                Assert.Equal(
                    (ReplayOutcome.Completed, 403, (string)null, (string)null),
                    (response.Outcome, response.StatusCode, response.Code, response.ManagedRefusal));
                Assert.True(response.Verification.Matches);
            }

            Assert.Equal("Managed Replay Refused", exchanges[imitated.Id].ReasonPhrase);
            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, "changed"),
                (refused.Outcome, refused.StatusCode, refused.Code, refused.ManagedRefusal));
            Assert.Null(refused.Verification);
            Assert.Equal(2, run.Value.Matched);
            foreach (IDataRecord row in new[] { "/forbidden", "/imitated" }.Select(path => capture.RowFor(path)))
            {
                Assert.Equal(
                    ("403", ResponseIntervention.None),
                    (new ProxyConnectionModel(row).Status, WebProxyCaptureSchema.ReadResponseIntervention(row)));
            }

            IDataRecord refusedRow = capture.RowFor("/refused");
            Assert.Equal(
                ("403", ResponseIntervention.ManagedReplayRefused),
                (new ProxyConnectionModel(refusedRow).Status, WebProxyCaptureSchema.ReadResponseIntervention(refusedRow)));
            Assert.Equal((2, 0), (origin.Requests, senders.Direct));
        }

        // A replay refuses CONNECT and WebSocket drafts as invalid before any sender; as bytes on a managed connection,
        // the capture refuses either as unsupported before its policy, recording no row. Nothing arrives or goes direct.
        [Fact]
        public async Task ConnectAndWebSocketRequests_NeverTravelARoute_AndTheCaptureRefusesTheirBytesWithoutARow()
        {
            const string Upgrade =
                "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
                "Sec-WebSocket-Version: 13";
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            var connect = new RequestReplayDraft { Method = "CONNECT", Url = GateCapture.OriginUrl + "/" };
            RequestReplayDraft webSocket = GateCapture.Draft("/socket");
            webSocket.HeadersText = Upgrade;

            var runs = new List<OperationResult<ReplayResult>>();
            foreach (RequestReplayDraft draft in new[] { connect, webSocket })
            {
                runs.Add(await senders.Operation().ExecuteAsync(
                    GateCapture.Managed(draft, lease, allowUnsafeMethods: true),
                    OperationContext.None,
                    CancellationToken.None).WaitAsync(GateCapture.Wait));
            }

            using ManagedReplayStream tunnel = await lease.OpenStreamAsync(GateCapture.Hop(), client: null, CancellationToken.None);
            string tunnelAnswer = await GateCapture.ExchangeRawAsync(tunnel, "CONNECT 127.0.0.1:9 HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n");
            using ManagedReplayStream socket = await lease.OpenStreamAsync(GateCapture.Hop(), client: null, CancellationToken.None);
            string socketAnswer = await GateCapture.ExchangeRawAsync(
                socket, "GET http://127.0.0.1:9/socket HTTP/1.1\r\nHost: 127.0.0.1:9\r\n" + Upgrade + "\r\n\r\n");
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.All(runs, run => Assert.Equal(
                (OperationOutcome.InvalidInput, ReplayOperation.RequestInvalidCode),
                (run.Outcome, Assert.Single(run.Diagnostics).Code)));
            foreach (string answer in new[] { tunnelAnswer, socketAnswer })
            {
                Assert.StartsWith("HTTP/1.1 403 Managed Replay Refused\r\n", answer, StringComparison.Ordinal);
            }

            Assert.Equal(ManagedReplayRefusal.Unsupported, tunnel.Refusal);
            Assert.Equal(ManagedReplayRefusal.Unsupported, socket.Refusal);
            Assert.Empty(capture.RowsFor(string.Empty));
            Assert.Equal((0, 0, 0), (origin.Requests, senders.Direct, senders.Own));
        }

        // One run sends a request several times in parallel, each with its own marker, and the origin answers once it holds
        // all: each is dispatched once, with its own answer, send identity and a row holding only its own exchange.
        [Fact]
        public async Task IdenticalConcurrentSends_EachGetTheirOwnAnswerAndRow_AndAreDispatchedOnce()
        {
            const int Sends = 8;
            var origin = GateOrigin.EchoingMarkersTogether(Sends);
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            ProxyConnectionModel[] captured = Enumerable.Range(0, Sends)
                .Select(index => GateCapture.Captured(index + 1, "/same", $"{GateOrigin.MarkerHeader}: m{index}"))
                .ToArray();
            var exchanges = new GateExchanges();

            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(ReplaySource.FromCaptures(captured), lease, new ReplayOptions(Parallelism: Sends), exchanges),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.True(run.Succeeded);
            Assert.Equal(Sends, run.Value.Items.Count);
            Assert.Equal(Sends, run.Value.Items.Select(item => item.ManagedSendId).Distinct().Count());
            Assert.Equal(Sends, origin.Requests);
            Assert.Equal(
                Enumerable.Range(0, Sends).Select(index => $"m{index}").Order(),
                origin.Arrivals.Select(arrival => arrival.Headers[GateOrigin.MarkerHeader]).Order());
            IReadOnlyList<IDataRecord> rows = capture.RowsFor("/same");
            Assert.Equal(Sends, rows.Count);
            foreach (ReplayItemResult item in run.Value.Items)
            {
                string marker = $"m{item.SourceIndex}";
                var provenance = new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0);
                Assert.Equal((ReplayOutcome.Completed, 200), (item.Outcome, item.StatusCode));
                Assert.Equal(marker, Encoding.ASCII.GetString(exchanges[item.Id].Response.Body));
                var row = new ProxyConnectionModel(
                    Assert.Single(rows, record => WebProxyCaptureSchema.ReadManagedReplay(record) == provenance));
                Assert.Equal(marker, row.RequestHeaders[GateOrigin.MarkerHeader]);
                Assert.Equal(marker, Encoding.ASCII.GetString(row.ResponseBody));
            }

            Assert.Equal((0, 0), (senders.Direct, capture.Proxy.ManagedConnections.ActiveCount));
            Assert.Empty(capture.Warnings);
        }

        // Under a round-trip latency a managed send takes about that long, as a device's request does; the route's first
        // send warms it up. Shaping is recorded per capture, not per row, so no row differs.
        [Fact]
        public async Task TheCapturesShaping_DelaysAManagedSend_AsItDelaysADevicesRequest()
        {
            const int LatencyMs = 1000;
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            ReplayItemResult unshaped = await GateCapture.SendAsync(senders.Operation(), lease, GateCapture.Draft("/unshaped"));
            capture.Controller.Shaping.Apply(new NetworkShapingProfile(NetworkShapingMode.Shape, LatencyMs: LatencyMs));
            ReplayItemResult shaped = await GateCapture.SendAsync(senders.Operation(), lease, GateCapture.Draft("/shaped"));
            var clock = Stopwatch.StartNew();
            using (HttpClient device = capture.CreateClient())
            {
                Assert.Equal(
                    "managed",
                    await device.GetStringAsync(GateCapture.OriginUrl + "/device").WaitAsync(GateCapture.Wait));
            }

            TimeSpan deviceTime = clock.Elapsed;
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            // Lower bounds only, less the shaping tests' margin for the timer's granularity (850 ms of 1000).
            TimeSpan least = TimeSpan.FromMilliseconds(LatencyMs * 0.85);
            Assert.Equal((ReplayOutcome.Completed, 200), (unshaped.Outcome, unshaped.StatusCode));
            Assert.Equal((ReplayOutcome.Completed, 200), (shaped.Outcome, shaped.StatusCode));
            Assert.True(shaped.Duration >= least, $"The shaped managed send took {shaped.Duration.TotalMilliseconds:F0} ms.");
            Assert.True(deviceTime >= least, $"The shaped device request took {deviceTime.TotalMilliseconds:F0} ms.");
            Assert.Equal((3, 0), (origin.Requests, senders.Direct));
        }
    }
}
