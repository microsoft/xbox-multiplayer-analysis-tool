// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Replay
{
    // Managed replay through a running capture: recorded as XMAT's process, unreadable requests refused unforwarded, and
    // a stop cancels a send in flight, which never goes direct. In-memory loopback origins only.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ManagedReplayCaptureTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task AManagedSend_GoesThroughTheCapture_WhichRecordsItAsXmatsOwnProcess()
        {
            var origin = new Origin(holds: false);
            var direct = new DirectSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            OperationResult<ReplayResult> run = await direct.Operation().ExecuteAsync(
                Managed(new RequestReplayDraft { Url = "http://127.0.0.1:9/managed-send" }, lease),
                OperationContext.None,
                CancellationToken.None);
            // Stopping the capture waits until the proxy has recorded every response it sent.
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal(
                (ReplayOutcome.Completed, 200, ReplayTransportOptions.ManagedName, (string)null),
                (item.Outcome, item.StatusCode, item.Transport, item.ManagedRefusal));
            Assert.NotNull(item.ManagedSendId);
            Assert.Equal((1, 0), (origin.Requests, direct.Count));
            Assert.Equal(new Uri("http://127.0.0.1:9/managed-send"), origin.LastUrl);
            var row = new ProxyConnectionModel(capture.RowFor("/managed-send"));
            Assert.Equal("200", row.Status);
            Assert.Equal(
                (ClientProcessStatus.Local, Environment.ProcessId),
                (row.ClientProcess.Status, row.ClientProcess.ProcessId));
            Assert.Equal(new ManagedReplayProvenance(item.ManagedSendId.Value, 0), row.ManagedReplay);
            Assert.Empty(capture.Warnings);
        }

        // Each hop is recorded under the send's identity, in order; the replay reports one send that followed one redirect.
        [Fact]
        public async Task ARedirectedSend_IsOneLogicalSend_WhoseCaptureRecordsEachHop()
        {
            var origin = new Origin(holds: false);
            var direct = new DirectSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            OperationResult<ReplayResult> run = await direct.Operation().ExecuteAsync(
                Managed(new RequestReplayDraft { Url = "http://127.0.0.1:9" + Origin.RedirectPath }, lease, maxRedirects: 1),
                OperationContext.None,
                CancellationToken.None);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal((ReplayOutcome.Completed, 200, 1), (item.Outcome, item.StatusCode, item.Redirects));
            Assert.NotNull(item.ManagedSendId);
            Assert.Equal((2, 0), (origin.Requests, direct.Count));
            Assert.Equal(new Uri("http://127.0.0.1:9" + Origin.RedirectTarget), origin.LastUrl);
            Assert.Equal(
                (new ManagedReplayProvenance(item.ManagedSendId.Value, 0), new ManagedReplayProvenance(item.ManagedSendId.Value, 1)),
                (WebProxyCaptureSchema.ReadManagedReplay(capture.RowFor(Origin.RedirectPath)),
                    WebProxyCaptureSchema.ReadManagedReplay(capture.RowFor(Origin.RedirectTarget))));
            Assert.Empty(capture.Warnings);
        }

        // Over 32 KiB of headers: the replay never takes the capture's 431 for the origin's, and the origin gets nothing.
        [Fact]
        public async Task ARequestThatTheCaptureCannotRead_IsRefusedAsRejected_AndNothingIsPassedOn()
        {
            var origin = new Origin(holds: false);
            var direct = new DirectSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            var draft = new RequestReplayDraft
            {
                Url = "http://127.0.0.1:9/oversized",
                HeadersText = "X-Oversized: " + new string('a', 40 * 1024),
            };

            OperationResult<ReplayResult> run = await direct.Operation().ExecuteAsync(
                Managed(draft, lease),
                OperationContext.None,
                CancellationToken.None);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, "rejected", 0L),
                (item.Outcome, item.StatusCode, item.Code, item.ManagedRefusal, item.ResponseBytes));
            Assert.NotNull(item.ManagedSendId);
            Assert.Equal((0, 0), (origin.Requests, direct.Count));
            Assert.Empty(capture.RowsFor("/oversized"));
        }

        // The route is invalidated first: the held send is cancelled, its connection ends, the run says its route ended.
        [Fact]
        public async Task StoppingTheCapture_CancelsASendInFlight_WhichNeverGoesDirect()
        {
            var origin = new Origin(holds: true);
            var direct = new DirectSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate, origin.Handler);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            Task<OperationResult<ReplayResult>> running = direct.Operation().ExecuteAsync(
                Managed(new RequestReplayDraft { Url = "http://127.0.0.1:9/held" }, lease),
                OperationContext.None,
                CancellationToken.None);
            await origin.Received.WaitAsync(Wait);

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            OperationResult<ReplayResult> result = await running.WaitAsync(Wait);

            Assert.Equal(
                (OperationOutcome.Cancelled, ReplayOperation.ManagedRouteClosedCode),
                (result.Outcome, Assert.Single(result.Diagnostics).Code));
            Assert.Equal((1, 0), (origin.Requests, direct.Count));
            Assert.False(lease.IsCurrent);
            Assert.Equal(0, capture.Proxy.ManagedConnections.ActiveCount);
        }

        private static ReplayRequest Managed(RequestReplayDraft draft, ManagedReplayRouteLease lease, int maxRedirects = 0)
        {
            Assert.NotNull(lease);
            return new ReplayRequest(
                ReplaySource.FromDraft(draft),
                new ReplayOptions(
                    MaxRedirects: maxRedirects,
                    AllowManagedProxy: true,
                    Transport: new ReplayTransportOptions(ManagedRoute: lease)));
        }

        // Every handler counts its requests, then answers 200, or holds each until its send is cancelled; RedirectPath
        // redirects to RedirectTarget on the same origin.
        private sealed class Origin(bool holds)
        {
            internal const string RedirectPath = "/redirect-from";
            internal const string RedirectTarget = "/redirect-to";
            private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _requests;
            private Uri _lastUrl;

            internal int Requests => Volatile.Read(ref _requests);

            internal Uri LastUrl => Volatile.Read(ref _lastUrl);

            internal Task Received => _received.Task;

            internal HttpMessageHandler Handler() => new Server(this);

            private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Volatile.Write(ref _lastUrl, request.RequestUri);
                Interlocked.Increment(ref _requests);
                _received.TrySetResult();
                if (holds)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                if (request.RequestUri.AbsolutePath == RedirectPath)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found)
                    {
                        Version = HttpVersion.Version11,
                        Content = new ByteArrayContent(Array.Empty<byte>()),
                    };
                    redirect.Headers.Location = new Uri(RedirectTarget, UriKind.Relative);
                    return redirect;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Version = HttpVersion.Version11,
                    Content = new ByteArrayContent("managed"u8.ToArray()),
                };
            }

            private sealed class Server(Origin origin) : HttpMessageHandler
            {
                protected override Task<HttpResponseMessage> SendAsync(
                    HttpRequestMessage request,
                    CancellationToken cancellationToken) =>
                    origin.AnswerAsync(request, cancellationToken);
            }
        }

        // What a run makes to send direct, which a managed run must never make; one would answer in memory only.
        private sealed class DirectSenders
        {
            private int _count;

            internal int Count => Volatile.Read(ref _count);

            internal ReplayOperation Operation() => new()
            {
                SenderFactory = () =>
                {
                    Interlocked.Increment(ref _count);
                    return new ReplaySender(new HttpMessageInvoker(new Origin(holds: false).Handler()), ownsInvoker: true);
                },
            };
        }
    }
}
