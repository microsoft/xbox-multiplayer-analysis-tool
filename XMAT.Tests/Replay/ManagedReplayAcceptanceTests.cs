// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.Cli;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    // Managed replay acceptance beyond the gate tests: stops in each send phase, post-pause changes, bodyless and
    // broken-off responses, broker framing, forged identity, untouched source rows and unselectable files; loopback only.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ManagedReplayAcceptanceTests
    {
        // Shaping at one kilobit a second would make these 2 MiB uploads take hours, so the stop must end them. Admission,
        // not body bytes, is awaited: the run is cancelled with nothing sent direct, the admitted send fails with the
        // route's code (never a refusal), no managed connection is left, and nothing reached the origin.
        [Fact]
        public async Task AStopOnceManagedUploadsAreAdmitted_EndsWithinItsBudget_AndTheSendsFailClosed()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            capture.Controller.Shaping.Apply(new NetworkShapingProfile(NetworkShapingMode.Shape, UpKbps: 1));
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, Upload("/upload"), allowUnsafeMethods: true);
            Task<ReplayExchange> admitted = AcceptanceCapture.StartAdmittedAsync(lease, Upload("/upload"));
            await GateCapture.UntilAsync(() => capture.Proxy.ManagedConnections.ActiveCount == 2);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            await AssertFailedClosedAsync(capture, lease, senders, running, admitted);
            Assert.Equal(0, origin.Requests);
        }

        // Each response is held 10 s (half the largest latency NetworkShapingProfile allows), then paced at one kilobit
        // a second, far beyond the budget. Each request reached the origin once and is never dispatched again; the run is
        // cancelled with nothing sent direct, the admitted send fails with the route's code, and no connection is left.
        [Fact]
        public async Task AStopWhileManagedResponsesWaitInTheShaping_DoesNotWaitForIt_AndBothSendsFailClosed()
        {
            var origin = GateOrigin.Answering(new string('s', 64 * 1024));
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            capture.Controller.Shaping.Apply(
                new NetworkShapingProfile(NetworkShapingMode.Shape, DownKbps: 1, LatencyMs: 10_000));
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, GateCapture.Draft("/shaped"));
            Task<ReplayExchange> admitted = AcceptanceCapture.StartAdmittedAsync(lease, GateCapture.Draft("/shaped"));
            await GateCapture.UntilAsync(() => origin.Requests == 2);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            await AssertFailedClosedAsync(capture, lease, senders, running, admitted);
            Assert.Equal(2, origin.Requests);
        }

        // Request-stage pauses never reached the origin; origin-response ones reached it once and are never dispatched
        // again. Either way the run is cancelled, nothing goes direct, the admitted send fails with the route's code.
        [Theory]
        [InlineData(nameof(BreakpointStage.Request), 0)]
        [InlineData(nameof(BreakpointStage.OriginResponse), 2)]
        public async Task AStopWhileManagedHopsArePaused_EndsWithinItsBudget_AndNeverDispatchesThemAgain(
            string stageName, int dispatched)
        {
            BreakpointStage stage = Enum.Parse<BreakpointStage>(stageName);
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await AcceptanceCapture.StartPausingAsync(
                certificate, origin.Handler, GateCapture.OriginUrl + "/paused", stage);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, GateCapture.Draft("/paused"));
            Task<ReplayExchange> admitted = AcceptanceCapture.StartAdmittedAsync(lease, GateCapture.Draft("/paused"));
            BreakpointOperatorView view = await AcceptanceCapture.PausesAsync(capture, shown => shown.Pending.Count == 2);
            Assert.All(view.Pending, pause => Assert.Equal(stage, pause.Stage));
            Assert.Equal(dispatched, origin.Requests);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            await AssertFailedClosedAsync(capture, lease, senders, running, admitted);
            Assert.Equal(dispatched, origin.Requests);
        }

        // Once the streamed response reached the replay whole, while the WebResponse script, which the test releases after
        // beginning the stop, still runs on its copy. The send stays completed, and no managed connection is left.
        [Fact]
        public async Task AStopDuringAManagedSendsFinalization_EndsWithinItsBudget_AndTheRowKeepsItsProvenance()
        {
            const string Event = "data: final\n\n";
            var origin = new GateOrigin((_, _) => Task.FromResult(EventStream(Event)));
            var senders = new GateSenders();
            using var entered = new ScriptSignal();
            using var release = new ScriptSignal();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await AcceptanceCapture.EnableScriptAsync(
                capture,
                WebServiceCaptureScriptableEventType.WebResponse,
                $"using (var entered = {entered.Open}) using (var release = {release.Open}) " +
                    "{ entered.Set(); release.WaitOne(20000); }");
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            ReplayItemResult item = await GateCapture.SendAsync(senders.Operation(), lease, GateCapture.Draft("/finalized"));
            Assert.True(await entered.WaitAsync());
            Task stopping = capture.Controller.StopProxyAsync();
            await GateCapture.UntilAsync(() => !lease.IsCurrent);
            release.Set();
            await stopping.WaitAsync(LiveProxyCapture.StopBudget);

            Assert.Equal(
                (ReplayOutcome.Completed, 200, (long)Event.Length),
                (item.Outcome, item.StatusCode, item.ResponseBytes));
            var row = new ProxyConnectionModel(capture.RowFor("/finalized"));
            Assert.Equal(new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0), row.ManagedReplay);
            Assert.True(row.HasRecordedResponseTimestamp);
            Assert.Equal(Event, Encoding.ASCII.GetString(row.ResponseBody));
            Assert.Equal((1, 0, 0), (origin.Requests, senders.Direct, capture.Proxy.ManagedConnections.ActiveCount));
        }

        // As a device's request does: it reaches the origin only then, once, and the send completes.
        [Fact]
        public async Task AManagedHopPausedAtARequestBreakpoint_CompletesWhenResumed_OnARowThatNamesItsSend()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await AcceptanceCapture.StartPausingAsync(
                certificate, origin.Handler, GateCapture.OriginUrl + "/resumed", BreakpointStage.Request);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, GateCapture.Draft("/resumed"));
            BreakpointOperatorView view = await AcceptanceCapture.PausesAsync(capture, shown => shown.Pending.Count == 1);
            Assert.Equal(0, origin.Requests);
            Assert.Equal(BreakpointDecisionStatus.Accepted, AcceptanceCapture.Resume(capture, view, view.Pending[0]));
            OperationResult<ReplayResult> run = await running.WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal((ReplayOutcome.Completed, 200, (string)null), (item.Outcome, item.StatusCode, item.ManagedRefusal));
            IDataRecord row = capture.RowFor("/resumed");
            Assert.Equal(
                ("200", ResponseIntervention.None),
                (new ProxyConnectionModel(row).Status, WebProxyCaptureSchema.ReadResponseIntervention(row)));
            Assert.Equal(
                new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0),
                WebProxyCaptureSchema.ReadManagedReplay(row));
            Assert.Equal((1, 0), (origin.Requests, senders.Direct));
        }

        // A pause cannot edit a request, but a trusted script's leftover work can: CheckOutbound sees the method became
        // DELETE as the hop leaves, refuses it as changed on its row and forwards nothing. They sync through named events.
        [Fact]
        public async Task AHopThatAScriptChangesWhileItIsPaused_IsRefusedAsItLeaves_AndNothingIsForwarded()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using var change = new ScriptSignal();
            using var changed = new ScriptSignal();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await AcceptanceCapture.StartPausingAsync(
                certificate, origin.Handler, GateCapture.OriginUrl + "/mutated", BreakpointStage.Request);
            await GateCapture.EnableRequestScriptAsync(
                capture,
                "var request = Params.Request; _ = System.Threading.Tasks.Task.Run(() => { " +
                    $"using var change = {change.Open}; using var changed = {changed.Open}; " +
                    "if (change.WaitOne(30000)) { request.Method = \"DELETE\"; changed.Set(); } });");
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, GateCapture.Draft("/mutated"));
            BreakpointOperatorView view = await AcceptanceCapture.PausesAsync(capture, shown => shown.Pending.Count == 1);
            change.Set();
            Assert.True(await changed.WaitAsync());
            Assert.Equal(BreakpointDecisionStatus.Accepted, AcceptanceCapture.Resume(capture, view, view.Pending[0]));
            OperationResult<ReplayResult> run = await running.WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal("GET", view.Pending[0].Method);
            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, "changed", 0L),
                (item.Outcome, item.StatusCode, item.Code, item.ManagedRefusal, item.ResponseBytes));
            IDataRecord row = capture.RowFor("/mutated");
            Assert.Equal(
                ("403", ResponseIntervention.ManagedReplayRefused),
                (new ProxyConnectionModel(row).Status, WebProxyCaptureSchema.ReadResponseIntervention(row)));
            Assert.Equal(
                new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0),
                WebProxyCaptureSchema.ReadManagedReplay(row));
            Assert.Equal((0, 0), (origin.Requests, senders.Direct));
        }

        [Theory]
        [InlineData(
            "request.Headers[\"Upgrade\"] = \"h2c\"; " + "request.Headers[\"Connection\"] = \"Upgrade\";",
            "unsupported")]
        [InlineData(
            "request.Headers[\"Host\"] = \"127.0.0.1:10\"; " + "request.Headers[\"Connection\"] = \"Host\";",
            "changed")]
        public async Task PostPauseConnectionHeadersAreCheckedBeforeTheyAreStripped(
            string headerChanges,
            string refusal)
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using var change = new ScriptSignal();
            using var changed = new ScriptSignal();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await AcceptanceCapture.StartPausingAsync(
                certificate,
                origin.Handler,
                GateCapture.OriginUrl + "/outbound-headers",
                BreakpointStage.Request);
            await GateCapture.EnableRequestScriptAsync(
                capture,
                "var request = Params.Request; _ = System.Threading.Tasks.Task.Run(() => { " +
                    $"using var change = {change.Open}; using var changed = {changed.Open}; " +
                    $"if (change.WaitOne(30000)) {{ {headerChanges} changed.Set(); }} }});");
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, GateCapture.Draft("/outbound-headers"));
            BreakpointOperatorView view =
                await AcceptanceCapture.PausesAsync(capture, shown => shown.Pending.Count == 1);
            change.Set();
            Assert.True(await changed.WaitAsync());
            Assert.Equal(BreakpointDecisionStatus.Accepted, AcceptanceCapture.Resume(capture, view, view.Pending[0]));
            OperationResult<ReplayResult> run = await running.WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, refusal, 0L),
                (item.Outcome, item.StatusCode, item.Code, item.ManagedRefusal, item.ResponseBytes));
            Assert.Equal((0, 0), (origin.Requests, senders.Direct));
        }

        // A HEAD 200 stating an unsent body's length, a 204 and a 304: the send completes without a body, on its own row
        // with its method, status and provenance; the origin answered exactly one request.
        [Theory]
        [InlineData("HEAD", 200)]
        [InlineData("GET", 204)]
        [InlineData("GET", 304)]
        public async Task ABodylessManagedResponse_CompletesOnceOnARowOfItsOwn(string method, int status)
        {
            var origin = new GateOrigin((_, _) => Task.FromResult(Bodyless(status)));
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            RequestReplayDraft draft = GateCapture.Draft("/bodyless");
            draft.Method = method;

            ReplayItemResult item = await GateCapture.SendAsync(senders.Operation(), lease, draft);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.Equal(
                (ReplayOutcome.Completed, status, 0L, (string)null),
                (item.Outcome, item.StatusCode, item.ResponseBytes, item.ManagedRefusal));
            var row = new ProxyConnectionModel(capture.RowFor("/bodyless"));
            Assert.Equal((status.ToString(CultureInfo.InvariantCulture), method), (row.Status, row.Method));
            Assert.Equal(new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0), row.ManagedReplay);
            Assert.Equal((1, 0, method), (origin.Requests, senders.Direct, Assert.Single(origin.Arrivals).Method));
        }

        // Dispatched once, never again. Streamed, the replay already has the head, so the send fails; buffered, the capture
        // answers 502 itself, which the send completes with (no refusal). Either way the row carries the send's provenance.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnOriginThatBreaksOffMidBody_IsDispatchedOnce_AndTheOutcomeAndRowAreTheSendsOwn(bool streamed)
        {
            const string Prefix = "data: first\n\n";
            var origin = new GateOrigin((_, _) => Task.FromResult(Interrupted(Prefix, streamed)));
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            ReplayItemResult item = await GateCapture.SendAsync(senders.Operation(), lease, GateCapture.Draft("/interrupted"));
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            IDataRecord row = capture.RowFor("/interrupted");
            var model = new ProxyConnectionModel(row);
            Assert.Equal(new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0), model.ManagedReplay);
            Assert.Equal((1, 0), (origin.Requests, senders.Direct));
            if (streamed)
            {
                Assert.Equal(
                    (ReplayOutcome.Failed, 0, ReplaySender.SendFailedCode, (string)null),
                    (item.Outcome, item.StatusCode, item.Code, item.ManagedRefusal));
                Assert.Equal(("200", Prefix), (model.Status, Encoding.ASCII.GetString(model.ResponseBody)));
            }
            else
            {
                Assert.Equal(
                    (ReplayOutcome.Completed, 502, (string)null, (string)null),
                    (item.Outcome, item.StatusCode, item.Code, item.ManagedRefusal));
                Assert.Equal(
                    ("502", ResponseIntervention.ProxyGenerated),
                    (model.Status, WebProxyCaptureSchema.ReadResponseIntervention(row)));
            }
        }

        // Frames of at most 64 KiB, ended by End (never Closed or Aborted) when the capture ended the answer: a
        // close-delimited reply and one whose last frame is three bytes short. The frames hold the answer byte for byte.
        [Theory]
        [InlineData(FramedAnswer.CloseDelimited)]
        [InlineData(FramedAnswer.LargeFinalChunk)]
        public async Task TheBrokerRelaysAWholeAnswer_FrameByFrame_AndEndsItWithEnd(string shape)
        {
            FramedAnswer answer = FramedAnswer.Of(shape);
            ManagedReplayRouteState route = GateBroker.Route(
                (_, _, _) => ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(answer.Response)));
            await using GateBroker broker = GateBroker.ForRoute(route);
            (NamedPipeClientStream control, ManagedReplayPipeResponse granted) = await broker.AcquireOnPipeAsync(route.CaptureId);
            using (control)
            using (NamedPipeClientStream data = await broker.OpenDataAsync())
            {
                Assert.Equal(
                    ManagedReplayPipeProtocol.StreamOperation,
                    (await GateBroker.ExchangeAsync(data, GateBroker.StreamRequest(route, granted.Token))).Type);
                await data.WriteAsync(Encoding.ASCII.GetBytes(GateBroker.Request)).AsTask().WaitAsync(GateCapture.Wait);

                (IReadOnlyList<int> lengths, byte[] relayed, byte ending) = await BrokerFrames.ReadAsync(data);

                Assert.Equal(ManagedReplayPipeProtocol.EndFrame, ending);
                Assert.Equal(answer.Response, relayed);
                Assert.All(lengths.Take(lengths.Count - 1), length => Assert.Equal(FramedAnswer.FrameBytes, length));
                if (shape == FramedAnswer.LargeFinalChunk)
                {
                    Assert.Equal((17, FramedAnswer.FrameBytes - 3), (lengths.Count, lengths[^1]));
                }
            }
        }

        // Whole, byte for byte: the close-delimited body until End, the Content-Length one across 17 frames; never direct.
        [Theory]
        [InlineData(FramedAnswer.CloseDelimited)]
        [InlineData(FramedAnswer.LargeFinalChunk)]
        public async Task ACliReplay_ReadsAFramedAnswerWhole_ByteForByte(string shape)
        {
            FramedAnswer answer = FramedAnswer.Of(shape);
            ManagedReplayRouteState route = GateBroker.Route(
                (_, _, _) => ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(answer.Response)));
            await using GateBroker broker = GateBroker.ForRoute(route);
            using ManagedReplayRouteSession session = await broker.AcquireSessionAsync(route.CaptureId);
            var senders = new GateSenders();
            var exchanges = new GateExchanges();

            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(GateCapture.Draft("/framed"), session.Lease, sink: exchanges),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);

            Assert.True(run.Succeeded, run.Diagnostics.FirstOrDefault()?.Code);
            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal(
                (ReplayOutcome.Completed, 200, (long)answer.Body.Length, ReplayTransportOptions.ManagedName),
                (item.Outcome, item.StatusCode, item.ResponseBytes, item.Transport));
            Assert.Equal(answer.Body, exchanges[item.Id].Response.Body);
            Assert.Equal((0, 1), (senders.Direct, senders.Own));
        }

        // Public headers carry no managed identity: a device request and response imitating XMAT's stored form, SAZ flags
        // and refusal get no provenance or refusal, also in a SAZ read back; the managed send keeps its own, unmatched.
        [Fact]
        public async Task HeadersThatImitateManagedIdentity_GiveADevicesRequestNoProvenance_InTheCaptureOrItsArchive()
        {
            Guid forged = Guid.NewGuid();
            string stored = new ManagedReplayProvenance(forged, 0).ToStoredValue();
            KeyValuePair<string, string>[] forgeries =
            [
                new("x-xmat-managed-replay", stored),
                new("ManagedReplay", stored),
                new("x-xmat-replay-managed-send", forged.ToString("N")),
                new("x-xmat-replay-managed-refusal", "changed"),
                new("x-xmat-response-intervention", "managed-replay-refused"),
            ];
            var origin = new GateOrigin((_, _) =>
            {
                HttpResponseMessage response = GateOrigin.Response(HttpStatusCode.OK, "answered");
                foreach (KeyValuePair<string, string> forgery in forgeries)
                {
                    response.Headers.TryAddWithoutValidation(forgery.Key, forgery.Value);
                }

                return Task.FromResult(response);
            });
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            using (HttpClient device = capture.CreateClient())
            using (var request = new HttpRequestMessage(HttpMethod.Get, GateCapture.OriginUrl + "/forged"))
            {
                foreach (KeyValuePair<string, string> forgery in forgeries)
                {
                    Assert.True(request.Headers.TryAddWithoutValidation(forgery.Key, forgery.Value));
                }

                using HttpResponseMessage answer = await device.SendAsync(request).WaitAsync(GateCapture.Wait);
                Assert.Equal("answered", await answer.Content.ReadAsStringAsync());
            }

            ReplayItemResult item = await GateCapture.SendAsync(senders.Operation(), lease, GateCapture.Draft("/approved"));
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            var provenance = new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0);
            IDataRecord forgedRow = capture.RowFor("/forged");
            IDataRecord approvedRow = capture.RowFor("/approved");
            var forgedModel = new ProxyConnectionModel(forgedRow);
            Assert.Contains(stored, forgedModel.RequestLineAndHeaders, StringComparison.Ordinal);
            Assert.Contains("managed-replay-refused", forgedModel.ResponseLineAndHeaders, StringComparison.Ordinal);
            Assert.Null(forgedModel.ManagedReplay);
            Assert.Equal(ResponseIntervention.None, WebProxyCaptureSchema.ReadResponseIntervention(forgedRow));
            Assert.Equal(provenance, WebProxyCaptureSchema.ReadManagedReplay(approvedRow));
            Assert.NotEqual(forged, provenance.SendId);

            using var folder = new AcceptanceFolder();
            string archive = Path.Join(folder.Root, "forged.saz");
            SazArchive.Write(archive, new[] { forgedModel, new ProxyConnectionModel(approvedRow) });
            ProxyConnectionModel[] imported = FiddlerSazHandler.ImportSazFile(archive, CancellationToken.None).ToArray();
            Assert.Null(Assert.Single(imported, model => model.Path.EndsWith("/forged", StringComparison.Ordinal)).ManagedReplay);
            Assert.Equal(
                provenance,
                Assert.Single(imported, model => model.Path.EndsWith("/approved", StringComparison.Ordinal)).ManagedReplay);
            Assert.Equal((2, 0), (origin.Requests, senders.Direct));
        }

        // The rows are a device's GET and POST, which a stop finished before the capture ran again to replay them.
        [Fact]
        public async Task ReplayingACapturesOwnRows_ThroughItsRoute_LeavesThemAsTheyWere_AndAddsRowsThatNameTheSends()
        {
            string[] paths = ["/original-get", "/original-post"];
            var origin = GateOrigin.Answering("original");
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using (HttpClient device = capture.CreateClient())
            {
                Assert.Equal(
                    "original",
                    await device.GetStringAsync(GateCapture.OriginUrl + paths[0]).WaitAsync(GateCapture.Wait));
                using var body = new StringContent("posted body");
                using HttpResponseMessage posted = await device
                    .PostAsync(GateCapture.OriginUrl + paths[1], body)
                    .WaitAsync(GateCapture.Wait);
                Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
            }

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            IDataRecord[] originals = paths.Select(path => capture.RowFor(path)).ToArray();
            Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> before =
                originals.ToDictionary(row => row.RowId, AcceptanceCapture.Stored);
            ProxyConnectionModel[] captured = originals.Select(row => new ProxyConnectionModel(row)).ToArray();

            await capture.Controller.StartProxyAsync(false);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(ReplaySource.FromCaptures(captured), lease, new ReplayOptions(AllowUnsafeMethods: true)),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.True(run.Succeeded, run.Diagnostics.FirstOrDefault()?.Code);
            for (int index = 0; index < paths.Length; index++)
            {
                ReplayItemResult item = Assert.Single(run.Value.Items, candidate => candidate.SourceIndex == index);
                IReadOnlyList<IDataRecord> rows = capture.RowsFor(paths[index]);
                IDataRecord original = Assert.Single(rows, row => before.ContainsKey(row.RowId));
                IDataRecord replayed = Assert.Single(rows, row => !before.ContainsKey(row.RowId));
                Assert.Equal((ReplayOutcome.Completed, 200), (item.Outcome, item.StatusCode));
                Assert.Equal(before[original.RowId], AcceptanceCapture.Stored(original));
                Assert.Null(WebProxyCaptureSchema.ReadManagedReplay(original));
                Assert.Equal(
                    new ManagedReplayProvenance(Assert.NotNull(item.ManagedSendId), 0),
                    WebProxyCaptureSchema.ReadManagedReplay(replayed));
            }

            Assert.Equal((4, 0), (origin.Requests, senders.Direct));
        }

        // Workers reconnect right after reading a response, before the last pipeline returns; each POST arrives once.
        [Fact]
        public async Task AFullyParallelManagedRun_IsNeverRefusedAsBusy_ByConnectionsThatItFinished()
        {
            const int Sends = 8 * ReplayOptions.MaxParallelism;
            var origin = GateOrigin.Answering("parallel");
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                GateCapture.Managed(
                    ReplaySource.FromDraft(Post("/parallel", "parallel-body")),
                    lease,
                    new ReplayOptions(Repeat: Sends, Parallelism: ReplayOptions.MaxParallelism, AllowUnsafeMethods: true)),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.True(run.Succeeded, run.Diagnostics.FirstOrDefault()?.Code);
            Assert.Equal(Sends, run.Value.Items.Count);
            Assert.Empty(run.Value.Items.Where(item => (item.Outcome, item.StatusCode) != (ReplayOutcome.Completed, 200))
                .Select(item => $"{item.Outcome} {item.StatusCode} {item.Code}"));
            Assert.Equal((Sends, 0), (origin.Requests, senders.Direct));
            Assert.All(
                origin.Arrivals,
                arrival => Assert.Equal(("POST", "parallel-body"), (arrival.Method, Encoding.ASCII.GetString(arrival.Body))));
        }

        // It asks again for up to a second from its first refusal: once a connection frees it goes out once, body and all;
        // else it fails as busy and reaches nothing. The connections hold their responses until the test releases them.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASendThatFindsTheCaptureFull_GoesOutOnceAConnectionFrees_OrFailsAsBusy(bool frees)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var origin = new GateOrigin(async (arrival, cancellationToken) =>
            {
                if (arrival.Url.AbsolutePath == "/held")
                {
                    await release.Task.WaitAsync(cancellationToken);
                }

                return GateOrigin.Response(HttpStatusCode.OK, arrival.Url.AbsolutePath);
            });
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            Task<OperationResult<ReplayResult>> holding = senders.Operation().ExecuteAsync(
                GateCapture.Managed(
                    ReplaySource.FromDraft(GateCapture.Draft("/held")),
                    lease,
                    new ReplayOptions(
                        Repeat: ManagedReplayConnections.Capacity, Parallelism: ManagedReplayConnections.Capacity)),
                OperationContext.None,
                CancellationToken.None);
            await GateCapture.UntilAsync(() => origin.Requests == ManagedReplayConnections.Capacity);

            var elapsed = Stopwatch.StartNew();
            Task<OperationResult<ReplayResult>> waiting = senders.Operation().ExecuteAsync(
                GateCapture.Managed(Post("/waited", "waited-body"), lease, allowUnsafeMethods: true),
                OperationContext.None,
                CancellationToken.None);
            if (frees)
            {
                // Refused while every connection is taken, the send is still asking for one.
                await Task.Delay(TimeSpan.FromMilliseconds(200));
                Assert.False(waiting.IsCompleted);
                release.SetResult();
            }

            OperationResult<ReplayResult> run = await waiting.WaitAsync(GateCapture.Wait);
            elapsed.Stop();
            release.TrySetResult();
            OperationResult<ReplayResult> held = await holding.WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            GateArrival[] arrivals = origin.Arrivals.Where(arrival => arrival.Url.AbsolutePath == "/waited").ToArray();
            if (frees)
            {
                Assert.Equal((ReplayOutcome.Completed, 200), (item.Outcome, item.StatusCode));
                GateArrival arrival = Assert.Single(arrivals);
                Assert.Equal(("POST", "waited-body"), (arrival.Method, Encoding.ASCII.GetString(arrival.Body)));
            }
            else
            {
                Assert.Equal((ReplayOutcome.Failed, ReplayOperation.ManagedRouteBusyCode), (item.Outcome, item.Code));
                Assert.True(
                    elapsed.Elapsed >= ReplaySender.ManagedBusyAllowance - TimeSpan.FromMilliseconds(50),
                    elapsed.Elapsed.ToString());
                Assert.Empty(arrivals);
            }

            Assert.All(
                held.Value.Items,
                heldItem => Assert.Equal((ReplayOutcome.Completed, 200), (heldItem.Outcome, heldItem.StatusCode)));
            Assert.Equal(0, senders.Direct);
        }

        private static RequestReplayDraft Post(string path, string body)
        {
            var draft = new RequestReplayDraft
            {
                Method = "POST",
                Url = GateCapture.OriginUrl + path,
                HeadersText = "Content-Type: text/plain",
            };
            draft.SetBodyBytes(Encoding.ASCII.GetBytes(body));
            return draft;
        }

        // A file with any member beyond its schema's, such as a managed route, its consent or a proxy, is refused whole.
        [Theory]
        [InlineData("\"managedProxy\":\"62af68e0-8d81-48a5-b684-631ca64ff825\"")]
        [InlineData("\"allowManagedProxy\":true")]
        [InlineData("\"transport\":{\"managedRoute\":\"62af68e0-8d81-48a5-b684-631ca64ff825\"}")]
        [InlineData("\"proxy\":\"http://127.0.0.1:9\"")]
        public void ARequestFileThatNamesATransport_IsRefusedWhole(string member)
        {
            byte[] file;
            using (var stream = new MemoryStream())
            {
                RequestFileWriter.Write(
                    GateCapture.Draft("/from-file"), ReplayHttpVersion.Http11, RequestFileProfile.Content, stream,
                    CancellationToken.None);
                file = stream.ToArray();
            }

            string text = Encoding.UTF8.GetString(file);
            Assert.StartsWith("{", text, StringComparison.Ordinal);

            Assert.Null(RequestFileReader.Read(file).Code);
            Assert.Equal(
                RequestFileCodes.Invalid,
                RequestFileReader.Read(Encoding.UTF8.GetBytes("{" + member + "," + text[1..])).Code);
        }

        // Provenance records what happened, never the transport: a SAZ row with its hop restored replays direct, even with
        // a route consent; only a run that selects a route (ReplayTransportOptions.ManagedRoute) sends through one.
        [Fact]
        public async Task AnArchivedRowWithManagedProvenance_ReplaysDirect_UnlessTheRunSelectsARoute()
        {
            var hop = new ManagedReplayProvenance(Guid.NewGuid(), 0);
            ProxyConnectionModel row = GateCapture.Captured(1, "/archived");
            row.RecordRowId = 1;
            row.SetManagedReplay(hop);
            using var folder = new AcceptanceFolder();
            string archive = Path.Join(folder.Root, "managed.saz");
            SazArchive.Write(archive, new[] { row });
            ProxyConnectionModel imported = Assert.Single(FiddlerSazHandler.ImportSazFile(archive, CancellationToken.None));
            Assert.Equal(hop, imported.ManagedReplay);
            var senders = new GateSenders();

            var items = new List<ReplayItemResult>();
            foreach (bool allowManagedProxy in new[] { false, true })
            {
                OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                    new ReplayRequest(
                        ReplaySource.FromCaptures(new[] { imported }), new ReplayOptions(AllowManagedProxy: allowManagedProxy)),
                    OperationContext.None,
                    CancellationToken.None).WaitAsync(GateCapture.Wait);
                Assert.True(run.Succeeded, run.Diagnostics.FirstOrDefault()?.Code);
                items.Add(Assert.Single(run.Value.Items));
            }

            Assert.All(items, item => Assert.Equal(
                (ReplayOutcome.Completed, 200, ReplayTransportOptions.DirectName, (Guid?)null),
                (item.Outcome, item.StatusCode, item.Transport, item.ManagedSendId)));
            Assert.Equal((2, 0), (senders.Direct, senders.Own));
        }

        // Inputs and request files select none without --managed-proxy and --allow-managed-proxy; xmat curl and compose
        // --raw refuse them, and save-request, which sends nothing, does not know them.
        [Fact]
        public void TheCommandLine_SelectsARouteOnlyWithItsOwnOptions()
        {
            const string CaptureId = "62af68e0-8d81-48a5-b684-631ca64ff825";
            foreach (CliParseResult parsed in new[]
            {
                "replay input.saz --request 1 --out o", "compose --request-file r.json --out o",
            }.Select(command => CliCommandLine.Parse(command.Split(' '))))
            {
                Assert.True(parsed.Succeeded, parsed.Error?.Message);
                Assert.Equal(
                    ((Guid?)null, false),
                    (parsed.Request.Replay.ManagedProxyCaptureId, parsed.Request.Replay.AllowManagedProxy));
            }

            foreach (string managed in new[]
            {
                "--managed-proxy " + CaptureId, "--allow-managed-proxy", "--managed-proxy " + CaptureId + " --allow-managed-proxy",
            })
            {
                CliParseResult curl = CliCommandLine.Parse(
                    ("curl --url http://127.0.0.1:9/ --out o --include-sensitive " + managed).Split(' '));
                CliParseResult raw = CliCommandLine.Parse(
                    ("compose --raw r.http --target http://127.0.0.1:9 --out o " + managed).Split(' '));
                CliParseResult saved = CliCommandLine.Parse(("save-request --url http://127.0.0.1:9/ --out o " + managed).Split(' '));

                Assert.Equal(("cli.usage.unsupported-option", CliCommandLine.CurlSendOnlyMessage), (curl.Error?.Code, curl.Error?.Message));
                Assert.Equal(("cli.usage.conflicting-options", CliCommandLine.RawOptionsMessage), (raw.Error?.Code, raw.Error?.Message));
                Assert.Equal("cli.usage.unknown-option", saved.Error?.Code);
            }
        }

        // Refused as unsupported rather than exported without the route.
        [Fact]
        public void ACurlExport_RefusesAManagedRoute()
        {
            ManagedReplayRouteState route = GateBroker.Route(
                (_, _, _) => throw new InvalidOperationException("An export opens no connection."));
            using ManagedReplayRouteLease lease = route.Acquire();

            CurlExportException refused = Assert.Throws<CurlExportException>(() => RequestCurlExporter.Prepare(
                GateCapture.Draft("/curl"), new ReplayTransportOptions(ManagedRoute: lease), 0, CancellationToken.None));

            Assert.Equal(CurlExportCodes.Unsupported, refused.Code);
            Assert.Equal(CurlUnsupported.ManagedRoute, refused.Reason);
        }

        // Sent there over TCP like any proxy client's; the capture records a device's request without provenance, even with
        // a route consent. Only a route that the run selects is managed.
        [Fact]
        public async Task AnExplicitProxyAtTheCapturesPort_StaysAnExplicitProxy_AndTheCaptureRecordsADevicesRequest()
        {
            var origin = GateOrigin.Answering("explicit");
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            var connections = new ConcurrentQueue<IPEndPoint>();
            capture.Proxy.ReceivedInitialConnection += (_, connection) =>
                connections.Enqueue(connection.ProcessContext?.ClientEndPoint);
            Assert.True(ReplayProxy.TryParse($"http://127.0.0.1:{capture.Port}", out ReplayProxy proxy));

            OperationResult<ReplayResult> run = await senders.Operation().ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(GateCapture.Draft("/explicit")),
                    new ReplayOptions(
                        AllowProxy: true, AllowManagedProxy: true, Transport: new ReplayTransportOptions(Proxy: proxy))),
                OperationContext.None,
                CancellationToken.None).WaitAsync(GateCapture.Wait);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.True(run.Succeeded, run.Diagnostics.FirstOrDefault()?.Code);
            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal(
                (ReplayOutcome.Completed, 200, ReplayTransportOptions.ProxyName, (Guid?)null),
                (item.Outcome, item.StatusCode, item.Transport, item.ManagedSendId));
            Assert.Null(WebProxyCaptureSchema.ReadManagedReplay(capture.RowFor("/explicit")));
            Assert.Contains(connections, endpoint => endpoint != null && IPAddress.IsLoopback(endpoint.Address));
            Assert.Equal((0, 1, 1), (senders.Direct, senders.Own, origin.Requests));
        }

        // Cancelled with ManagedRouteClosedCode and no direct sender; an admitted send failed with the route's code; the
        // route ended, and no managed connection is held.
        private static async Task AssertFailedClosedAsync(
            LiveProxyCapture capture,
            ManagedReplayRouteLease lease,
            GateSenders senders,
            Task<OperationResult<ReplayResult>> running,
            Task<ReplayExchange> admitted = null)
        {
            OperationResult<ReplayResult> run = await running.WaitAsync(GateCapture.Wait);
            Assert.Equal(
                (OperationOutcome.Cancelled, ReplayOperation.ManagedRouteClosedCode),
                (run.Outcome, Assert.Single(run.Diagnostics).Code));
            if (admitted != null)
            {
                ReplayExchange exchange = await admitted.WaitAsync(GateCapture.Wait);
                Assert.Equal(
                    (ReplayOutcome.Failed, ReplayOperation.ManagedRouteClosedCode, (string)null),
                    (exchange.Outcome, exchange.Code, exchange.ManagedRefusal));
            }

            Assert.Equal((0, 1), (senders.Direct, senders.Own));
            Assert.False(lease.IsCurrent);
            Assert.Equal(0, capture.Proxy.ManagedConnections.ActiveCount);
        }

        private static RequestReplayDraft Upload(string path)
        {
            RequestReplayDraft draft = GateCapture.Draft(path);
            draft.Method = "POST";
            draft.HeadersText = "Content-Type: application/octet-stream";
            draft.BodyText = new string('u', 2 * 1024 * 1024);
            return draft;
        }

        private static HttpResponseMessage EventStream(string text)
        {
            var content = new ByteArrayContent(Encoding.ASCII.GetBytes(text));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version11, Content = content };
        }

        private static HttpResponseMessage Interrupted(string prefix, bool streamed)
        {
            var content = new StreamContent(new InterruptedBody(Encoding.ASCII.GetBytes(prefix)));
            content.Headers.ContentLength = 64;
            content.Headers.ContentType = new MediaTypeHeaderValue(streamed ? "text/event-stream" : "text/plain");
            return new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version11, Content = content };
        }

        // A HEAD's 200 states the length of a body that it does not send.
        private static HttpResponseMessage Bodyless(int status)
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Version = HttpVersion.Version11 };
            if (status == 200)
            {
                response.Content = new ByteArrayContent(Array.Empty<byte>());
                response.Content.Headers.ContentLength = 5;
            }

            return response;
        }
    }
}
