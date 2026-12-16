// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.Operations;
using XMAT.Operations.Analysis;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Proxy;

namespace XMAT.Tests.Replay
{
    // Replay through an upstream HTTP proxy: the proxy URL that is accepted, the proxy that the handler uses,
    // the checks and the permission that come before anything is sent, what the proxy receives, and how its failures are
    // reported. Loopback proxies and servers only; the HTTPS ones use in-memory certificate authorities, trusted only by
    // the senders that a test builds to trust them. The canaries stand for a request's credentials and data.
    public sealed class ReplayProxyTests : IDisposable
    {
        private const string Host = "xmat-proxy.test";
        private const string Canary = "XMATPROXYCANARY";
        private readonly TestCertificateAuthority _authority = new();
        private readonly string _directory = Path.Join(
            AppContext.BaseDirectory, "HeadlessTestArtifacts", "Replay", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            _authority.Dispose();
            TestFolderCleanup.Delete(_directory);
        }

        [Theory]
        [InlineData("http://proxy.test", "proxy.test", 80, "http://proxy.test:80")]
        [InlineData("http://proxy.test:8080/", "proxy.test", 8080, "http://proxy.test:8080")]
        [InlineData("HTTP://Proxy.Example-1.test:3128", "proxy.example-1.test", 3128, "http://proxy.example-1.test:3128")]
        [InlineData("http://localhost:1", "localhost", 1, "http://localhost:1")]
        [InlineData("http://127.0.0.1:65535", "127.0.0.1", 65535, "http://127.0.0.1:65535")]
        [InlineData("http://[::1]:8888", "::1", 8888, "http://[::1]:8888")]
        [InlineData("http://[2001:DB8::1]", "2001:db8::1", 80, "http://[2001:db8::1]:80")]
        [InlineData("http://xn--bcher-kva.example:8080", "xn--bcher-kva.example", 8080, "http://xn--bcher-kva.example:8080")]
        public void Proxy_AcceptsAnHttpHostAndPort_InCanonicalForm(string text, string host, int port, string canonical)
        {
            Assert.True(ReplayProxy.TryParse(text, out ReplayProxy proxy));

            Assert.Equal((host, port, canonical), (proxy.Host, proxy.Port, proxy.ToString()));
            Assert.Equal((host, port), (proxy.ToUri().IdnHost, proxy.ToUri().Port));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("proxy.test:8080")]
        [InlineData("https://proxy.test:8080")]
        [InlineData("socks5://127.0.0.1:1080")]
        [InlineData("http://")]
        [InlineData("http:///")]
        [InlineData("http://:8080")]
        [InlineData("http://user:pass@proxy.test:8080")]
        [InlineData("http://user@proxy.test")]
        [InlineData("http://proxy.test:8080/path")]
        [InlineData("http://proxy.test/?q=1")]
        [InlineData("http://proxy.test#f")]
        [InlineData("http://proxy.test//")]
        [InlineData("http://proxy.test:")]
        [InlineData("http://proxy.test:0")]
        [InlineData("http://proxy.test:65536")]
        [InlineData("http://proxy.test:080")]
        [InlineData("http://proxy.test:+80")]
        [InlineData("http://proxy.test:80:80")]
        [InlineData("http://proxy.test.")]
        [InlineData("http://proxy..test")]
        [InlineData("http://-proxy.test")]
        [InlineData("http://proxy-.test")]
        [InlineData("http://pro_xy.test")]
        [InlineData("http://proxy.123")]
        [InlineData("http://proxy.0x10")]
        [InlineData("http://b\u00fccher.example")]
        [InlineData("http://127.1")]
        [InlineData("http://127.0.0.1.5")]
        [InlineData("http://010.0.0.1")]
        [InlineData("http://256.0.0.1")]
        [InlineData("http://2130706433")]
        [InlineData("http://0x7f.0.0.1")]
        [InlineData("http://0x7F000001")]
        [InlineData(" http://proxy.test")]
        [InlineData("http://proxy.test ")]
        [InlineData("http://proxy.test\\")]
        [InlineData("http:\\\\proxy.test")]
        [InlineData("http://proxy%2Etest")]
        [InlineData("http://[fe80::1%253]:80")]
        [InlineData("http://[::1]8080")]
        [InlineData("http://[::1]:")]
        [InlineData("http://[127.0.0.1]:80")]
        [InlineData("http://[]:80")]
        [InlineData("http://::1:80")]
        public void Proxy_RefusesEverythingElse(string text) => Assert.False(ReplayProxy.TryParse(text, out _));

        [Fact]
        public void Proxy_HostNamesKeepToDnsLengths()
        {
            string label = new('a', 63);
            string longest = string.Join('.', label, label, label, new string('b', 61));

            Assert.Equal(253, longest.Length);
            Assert.True(ReplayProxy.TryParse("http://" + longest, out _));
            Assert.False(ReplayProxy.TryParse("http://" + longest + "c", out _));
            Assert.False(ReplayProxy.TryParse("http://" + new string('a', 64) + ".test", out _));
        }

        // The HTTP stack sends a request directly when its proxy throws or names none (HttpConnectionPoolManager), so every
        // member of FixedProxy answers for any destination, and no credentials can be given to it.
        [Fact]
        public void FixedProxy_SendsEveryDestinationThroughTheProxy_AndNeverThrows()
        {
            var proxy = new FixedProxy(Proxy("http://127.0.0.1:3128"));
            Uri[] destinations =
            {
                null, new("http://127.0.0.1/"), new("http://localhost/"), new("https://[::1]:443/"), new("https://e.test/x"),
                new("file:///c:/x"),
            };

            foreach (Uri destination in destinations)
            {
                Assert.Equal(new Uri("http://127.0.0.1:3128/"), proxy.GetProxy(destination));
                Assert.False(proxy.IsBypassed(destination));
            }

            proxy.Credentials = CredentialCache.DefaultCredentials;
            Assert.Null(proxy.Credentials);
        }

        // Only a sender made for a proxy uses one, and never the system's proxy or any proxy credentials; a handler is made
        // for an endpoint or a proxy, never both.
        [Fact]
        public void OnlyAProxySender_UsesAProxy_WithoutCredentials()
        {
            ReplayProxy proxy = Proxy("http://127.0.0.1:3128");
            using SocketsHttpHandler through = ReplaySender.CreateHandler(new ReplaySenderSetup(Proxy: proxy));
            using SocketsHttpHandler direct = ReplaySender.CreateHandler();

            Assert.True(through.UseProxy);
            Assert.Equal(new Uri("http://127.0.0.1:3128/"), Assert.IsType<FixedProxy>(through.Proxy).GetProxy(null));
            Assert.Null(through.DefaultProxyCredentials);
            Assert.Null(through.Credentials);
            Assert.Null(through.ConnectCallback);
            Assert.False(direct.UseProxy);
            Assert.Throws<ArgumentException>(
                () => ReplaySender.CreateHandler(new ReplaySenderSetup(ConnectTo: Endpoint("127.0.0.1:443"), Proxy: proxy)));
        }

        // Everything is checked before anything is sent: a proxy is never combined with a connect-to endpoint, in a preview
        // too, and a run sends nothing through a proxy without its permission. The preview names the permission instead.
        // A run that may send gets a sender of its own, made for the proxy; the direct sender is never used.
        [Theory]
        [InlineData(true, true, ReplayOperation.ProxyConnectToCode, ReplayOperation.ProxyConnectToCode)]
        [InlineData(false, false, null, ReplayOperation.ProxyPolicyCode)]
        [InlineData(false, true, null, null)]
        public async Task TheProxy_IsCheckedAndAllowed_BeforeAnythingIsSent(
            bool connectTo, bool allowProxy, string previewCode, string runCode)
        {
            ReplayProxy proxy = Proxy("http://127.0.0.1:3128");
            var transport = new ReplayTransportOptions(ConnectTo: connectTo ? Endpoint("127.0.0.1:443") : null, Proxy: proxy);
            var setups = new List<ReplaySenderSetup>();
            int directSenders = 0;
            var operation = new ReplayOperation
            {
                SenderFactory = () =>
                {
                    directSenders++;
                    return Answering();
                },
                OwnSenderFactory = setup =>
                {
                    setups.Add(setup);
                    return Answering();
                },
            };
            ReplaySource source = ReplaySource.FromDraft(CanaryDraft($"https://{Host}/item"));
            var options = new ReplayOptions(AllowUnsafeMethods: true, AllowConnectTo: true, AllowProxy: allowProxy, Transport: transport);

            OperationResult<ReplayPlanPreview> preview = operation.Preview(source, options);
            OperationResult<ReplayResult> run = await operation.ExecuteAsync(
                new ReplayRequest(source, options), OperationContext.None, CancellationToken.None);

            Assert.Equal(previewCode, preview.Diagnostics.SingleOrDefault()?.Code);
            Assert.Equal(runCode, run.Diagnostics.SingleOrDefault()?.Code);
            Assert.Equal(0, directSenders);
            Assert.Equal(
                runCode == null ? new[] { new ReplaySenderSetup(Proxy: proxy) } : Array.Empty<ReplaySenderSetup>(), setups);
            if (preview.Succeeded)
            {
                Assert.True(preview.Value.UsesProxy);
                Assert.Same(transport, preview.Value.Transport);
            }

            if (run.Succeeded)
            {
                Assert.Equal(ReplayTransportOptions.ProxyName, Assert.Single(run.Value.Items).Transport);
            }
        }

        // A proxy consent covers no capture. The send's one connection is the route's, for the approved hop, carrying the
        // request in absolute form with the URL's Host, under the identity that the capture records for the hop.
        [Theory]
        [InlineData(false, false, ReplayOperation.ManagedRoutePolicyCode)]
        [InlineData(true, false, ReplayOperation.ManagedRoutePolicyCode)]
        [InlineData(false, true, null)]
        public async Task ManagedRoute_SendsOnlyWithItsOwnConsent_ThroughTheRoutesConnectionForTheHop(
            bool allowProxy, bool allowManagedProxy, string code)
        {
            var route = new ScriptedRoute(ScriptedConnection.Answering(Ok("managed")));
            using ManagedReplayRouteLease lease = route.State.Acquire();
            var transport = new ReplayTransportOptions(ManagedRoute: lease);
            var setups = new List<ReplaySenderSetup>();
            int directSenders = 0;
            var operation = new ReplayOperation
            {
                SenderFactory = () =>
                {
                    directSenders++;
                    return Answering();
                },
                OwnSenderFactory = setup =>
                {
                    setups.Add(setup);
                    return new ReplaySender(setup);
                },
            };
            ReplaySource source = ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/item" });

            OperationResult<ReplayPlanPreview> preview = operation.Preview(source, new ReplayOptions(Transport: transport));
            OperationResult<ReplayResult> run = await operation.ExecuteAsync(
                new ReplayRequest(
                    source,
                    new ReplayOptions(AllowProxy: allowProxy, AllowManagedProxy: allowManagedProxy, Transport: transport)),
                OperationContext.None,
                CancellationToken.None);

            Assert.True(preview.Succeeded);
            Assert.Equal((true, false), (preview.Value.UsesManagedProxy, preview.Value.UsesProxy));
            Assert.Equal(code, run.Diagnostics.SingleOrDefault()?.Code);
            Assert.Equal(0, directSenders);
            if (code != null)
            {
                Assert.Empty(setups);
                Assert.Empty(route.Opened);
                return;
            }

            Assert.Equal(new[] { new ReplaySenderSetup(ManagedRoute: lease) }, setups);
            ReplayItemResult item = Assert.Single(run.Value.Items);
            (ManagedReplayHop hop, ScriptedConnection connection) = Assert.Single(route.Opened);
            Assert.Equal(
                (ReplayOutcome.Completed, 200, ReplayTransportOptions.ManagedName, (string)null),
                (item.Outcome, item.StatusCode, item.Transport, item.ManagedRefusal));
            Assert.Equal(
                ("GET", "http://127.0.0.1:8081/", "127.0.0.1:8081", item.ManagedSendId, 0),
                (hop.Method, hop.Origin.ToString(), hop.Authority, (Guid?)hop.SendId, hop.Hop));
            Assert.StartsWith("GET http://127.0.0.1:8081/item HTTP/1.1\r\n", connection.Request, StringComparison.Ordinal);
            Assert.Contains("\r\nHost: 127.0.0.1:8081\r\n", connection.Request, StringComparison.Ordinal);
            Assert.True(connection.Disposed);
        }

        // Neither connection outlives the send.
        [Fact]
        public async Task ManagedRoute_SendsEachRedirectHopOnAConnectionOfItsOwn_UnderOneSendIdentity()
        {
            var route = new ScriptedRoute(
                ScriptedConnection.Answering("HTTP/1.1 302 Found\r\nLocation: /next\r\nContent-Length: 0\r\n\r\n"),
                ScriptedConnection.Answering(Ok("next")));
            using ManagedReplayRouteLease lease = route.State.Acquire();
            var operation = new ReplayOperation();

            OperationResult<ReplayResult> run = await operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://[::1]:8081/first" }),
                    new ReplayOptions(MaxRedirects: 1, AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal((ReplayOutcome.Completed, 200, 1), (item.Outcome, item.StatusCode, item.Redirects));
            Assert.Equal(
                new[] { (item.ManagedSendId, 0), (item.ManagedSendId, 1) },
                route.Opened.Select(opened => ((Guid?)opened.Hop.SendId, opened.Hop.Hop)));
            Assert.NotNull(item.ManagedSendId);
            Assert.StartsWith("GET http://[::1]:8081/first HTTP/1.1\r\n", route.Opened[0].Connection.Request, StringComparison.Ordinal);
            Assert.StartsWith("GET http://[::1]:8081/next HTTP/1.1\r\n", route.Opened[1].Connection.Request, StringComparison.Ordinal);
            Assert.All(route.Opened, opened => Assert.True(opened.Connection.Disposed));
        }

        // A refused hop fails with the refusal; the capture's response for it, whatever its status, is never the result.
        [Theory]
        [InlineData("changed", "HTTP/1.1 403 Managed Replay Refused\r\nContent-Length: 0\r\n\r\n")]
        [InlineData("loop", "HTTP/1.1 508 Loop Detected\r\nContent-Length: 0\r\n\r\n")]
        [InlineData("rejected", "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok")]
        public async Task ManagedRoute_ACapturesRefusal_IsTheResult_NeverTheResponseItWrote(string reason, string response)
        {
            Assert.True(ManagedReplayRefusals.TryParse(reason, out ManagedReplayRefusal refusal));
            var route = new ScriptedRoute(ScriptedConnection.Answering(response, refusal));
            using ManagedReplayRouteLease lease = route.State.Acquire();

            OperationResult<ReplayResult> run = await new ReplayOperation().ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal(
                (ReplayOutcome.Failed, 0, ReplayOperation.ManagedRouteRefusedCode, reason, 0L),
                (item.Outcome, item.StatusCode, item.Code, item.ManagedRefusal, item.ResponseBytes));
            Assert.Equal(Assert.Single(route.Opened).Hop.SendId, item.ManagedSendId);
        }

        // For any reason but a lack of room, the send fails at once with that reason, after one attempt.
        [Theory]
        [InlineData(ReplayOperation.ManagedRouteClosedCode)]
        [InlineData(ManagedReplayRouteClient.FailedCode)]
        [InlineData(ManagedReplayRouteClient.InvalidRequestCode)]
        [InlineData(ManagedReplayRouteClient.IdentityInvalidCode)]
        [InlineData(ManagedReplayRouteClient.UnavailableCode)]
        public async Task ManagedRoute_AConnectionThatTheCaptureCannotOpen_FailsTheSendWithItsReason(string reason)
        {
            var route = new CrowdedRoute((_, _) => throw new ManagedReplayRouteException(reason));
            using ManagedReplayRouteLease lease = route.State.Acquire();

            OperationResult<ReplayResult> run = await new ReplayOperation().ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal((ReplayOutcome.Failed, reason, (string)null), (item.Outcome, item.Code, item.ManagedRefusal));
            Assert.Single(route.Attempts);
        }

        // For the same hop of the same send, on each redirect hop alike; only the opened connection carries the request.
        [Fact]
        public async Task ManagedRoute_ACaptureWithoutRoomYet_IsAskedAgainForEachHop_AndTheRequestIsSentOnce()
        {
            ScriptedConnection[] connections =
            [
                ScriptedConnection.Answering(
                    "HTTP/1.1 307 Temporary Redirect\r\nLocation: /next\r\nContent-Length: 0\r\n\r\n"),
                ScriptedConnection.Answering(Ok("next")),
            ];
            int[] refusals = [2, 1];
            var route = new CrowdedRoute((hop, earlier) =>
                earlier < refusals[hop.Hop] ? throw Busy() : ValueTask.FromResult<ManagedReplayStream>(connections[hop.Hop]));
            using ManagedReplayRouteLease lease = route.State.Acquire();
            var draft = new RequestReplayDraft
            {
                Method = "POST",
                Url = "http://127.0.0.1:8081/first",
                HeadersText = "Content-Type: text/plain",
            };
            draft.SetBodyBytes(Encoding.ASCII.GetBytes(Canary + "-body"));

            OperationResult<ReplayResult> run = await new ReplayOperation().ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(draft),
                    new ReplayOptions(
                        MaxRedirects: 1,
                        AllowUnsafeMethods: true,
                        AllowManagedProxy: true,
                        Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal((ReplayOutcome.Completed, 200, 1), (item.Outcome, item.StatusCode, item.Redirects));
            Assert.NotNull(item.ManagedSendId);
            Assert.Equal(
                new[] { 0, 0, 0, 1, 1 }.Select(hop => (item.ManagedSendId, hop)),
                route.Attempts.Select(attempt => ((Guid?)attempt.SendId, attempt.Hop)));
            Assert.StartsWith("POST http://127.0.0.1:8081/first HTTP/1.1\r\n", connections[0].Request, StringComparison.Ordinal);
            Assert.StartsWith("POST http://127.0.0.1:8081/next HTTP/1.1\r\n", connections[1].Request, StringComparison.Ordinal);
            Assert.All(connections, connection => Assert.Equal(1, Occurrences(connection.Request, Canary + "-body")));
        }

        // Asked again in between, never in a tight loop, and always for the same hop of the same send.
        [Fact]
        public async Task ManagedRoute_ACaptureThatStaysWithoutRoom_FailsTheSendAsBusy_OnceTheAllowanceHasPassed()
        {
            var route = new CrowdedRoute((_, _) => throw Busy());
            using ManagedReplayRouteLease lease = route.State.Acquire();
            var elapsed = Stopwatch.StartNew();

            OperationResult<ReplayResult> run = await new ReplayOperation().ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);
            elapsed.Stop();

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal((ReplayOutcome.Failed, ReplayOperation.ManagedRouteBusyCode), (item.Outcome, item.Code));
            Assert.True(
                elapsed.Elapsed >= ReplaySender.ManagedBusyAllowance - TimeSpan.FromMilliseconds(50),
                elapsed.Elapsed.ToString());
            List<ManagedReplayHop> attempts = route.Attempts;
            Assert.InRange(attempts.Count, 2, 1 + (int)(ReplaySender.ManagedBusyAllowance / TimeSpan.FromMilliseconds(25)));
            Assert.All(attempts, attempt => Assert.Equal((item.ManagedSendId, 0), ((Guid?)attempt.SendId, attempt.Hop)));
            Assert.True(lease.IsCurrent);
        }

        // The caller's cancellation or the send's own timeout ends the send while the capture is still asked, and a
        // connection opened after that carries nothing: the hop's handler, gone with the send, closes it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManagedRoute_WaitingForRoom_EndsWithTheCallersCancellation_OrTheSendsTimeout(bool timesOut)
        {
            var asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = new TaskCompletionSource<ManagedReplayStream>(TaskCreationOptions.RunContinuationsAsynchronously);
            var route = new CrowdedRoute((_, earlier) =>
            {
                if (earlier == 0)
                {
                    throw Busy();
                }

                asking.TrySetResult();
                return new ValueTask<ManagedReplayStream>(opening.Task);
            });
            using ManagedReplayRouteLease lease = route.State.Acquire();
            using var caller = new CancellationTokenSource();

            Task<OperationResult<ReplayResult>> running = new ReplayOperation().ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(
                        Timeout: timesOut ? TimeSpan.FromMilliseconds(250) : null,
                        AllowManagedProxy: true,
                        Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                caller.Token);
            await asking.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (!timesOut)
            {
                caller.Cancel();
            }

            OperationResult<ReplayResult> result = await running.WaitAsync(TimeSpan.FromSeconds(10));
            if (timesOut)
            {
                ReplayItemResult item = Assert.Single(result.Value.Items);
                Assert.Equal((ReplayOutcome.TimedOut, ReplaySender.TimeoutCode), (item.Outcome, item.Code));
            }
            else
            {
                Assert.Equal(
                    (OperationOutcome.Cancelled, "replay.cancelled"),
                    (result.Outcome, Assert.Single(result.Diagnostics).Code));
            }

            Assert.False(opening.Task.IsCompleted);
            ScriptedConnection late = ScriptedConnection.Answering(Ok("late"));
            opening.SetResult(late);
            await GateCapture.UntilAsync(() => late.Disposed);
            Assert.Equal(string.Empty, late.Request);
            Assert.Equal(2, route.Attempts.Count);
            Assert.True(lease.IsCurrent);
        }

        // Never as busy, and nothing goes direct.
        [Fact]
        public async Task ManagedRoute_ThatEndsWhileAHopWaitsForRoom_CancelsTheRunAsClosed()
        {
            var refusedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var route = new CrowdedRoute((_, earlier) =>
            {
                if (earlier > 0)
                {
                    refusedAgain.TrySetResult();
                }

                throw Busy();
            });
            using ManagedReplayRouteLease lease = route.State.Acquire();
            int directSenders = 0;
            var operation = new ReplayOperation
            {
                SenderFactory = () =>
                {
                    directSenders++;
                    return Answering();
                },
            };

            Task<OperationResult<ReplayResult>> running = operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);
            await refusedAgain.Task.WaitAsync(TimeSpan.FromSeconds(10));
            route.State.Invalidate();
            OperationResult<ReplayResult> result = await running.WaitAsync(TimeSpan.FromSeconds(10));

            OperationDiagnostic diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(
                (OperationOutcome.Cancelled, ReplayOperation.ManagedRouteClosedCode, OperationDiagnosticSeverity.Info),
                (result.Outcome, diagnostic.Code, diagnostic.Severity));
            Assert.Equal(0, directSenders);
            Assert.False(lease.IsCurrent);
        }

        [Fact]
        public async Task ManagedRoute_InvalidationCancelsTheRunAndNeverFallsBackToDirect()
        {
            ScriptedConnection connection = ScriptedConnection.Silent();
            var route = new ScriptedRoute(connection);
            using ManagedReplayRouteLease lease = route.State.Acquire();
            int directSenders = 0;
            var operation = new ReplayOperation
            {
                SenderFactory = () =>
                {
                    directSenders++;
                    return Answering();
                },
            };
            Task<OperationResult<ReplayResult>> running = operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);

            await connection.Written.WaitAsync(TimeSpan.FromSeconds(10));
            route.State.Invalidate();
            OperationResult<ReplayResult> result = await running;

            OperationDiagnostic diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(
                (OperationOutcome.Cancelled, ReplayOperation.ManagedRouteClosedCode, OperationDiagnosticSeverity.Info),
                (result.Outcome, diagnostic.Code, diagnostic.Severity));
            Assert.Equal(0, directSenders);
            Assert.True(connection.Aborted);
            Assert.False(lease.IsCurrent);
        }

        // Only the route's end gives ManagedRouteClosedCode; a caller's cancellation, even with the route ended too, gives
        // replay.cancelled; the run is Cancelled either way. The send waits for release, so the run sees both at once.
        [Theory]
        [InlineData(true, false, ReplayOperation.ManagedRouteClosedCode)]
        [InlineData(false, true, "replay.cancelled")]
        [InlineData(true, true, "replay.cancelled")]
        public async Task ManagedRoute_ARunThatOnlyItsRouteEnded_SaysSo_ButTheCallersCancellationWins(
            bool routeEnds, bool callerCancels, string code)
        {
            var route = new ScriptedRoute();
            using ManagedReplayRouteLease lease = route.State.Acquire();
            var handler = new GatedHandler();
            using var caller = new CancellationTokenSource();
            var operation = new ReplayOperation
            {
                OwnSenderFactory = _ => new ReplaySender(new HttpMessageInvoker(handler), ownsInvoker: true),
            };
            Task<OperationResult<ReplayResult>> running = operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                caller.Token);
            await handler.Sending.WaitAsync(TimeSpan.FromSeconds(10));

            if (callerCancels)
            {
                caller.Cancel();
            }

            if (routeEnds)
            {
                route.State.Invalidate();
            }

            handler.Release();
            OperationResult<ReplayResult> result = await running.WaitAsync(TimeSpan.FromSeconds(30));

            OperationDiagnostic diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(
                (OperationOutcome.Cancelled, code, OperationDiagnosticSeverity.Info),
                (result.Outcome, diagnostic.Code, diagnostic.Severity));
        }

        // As the capture file is about to be read, after the route is linked; with neither it succeeds, opening nothing.
        [Theory]
        [InlineData(true, false, ReplayOperation.ManagedRouteClosedCode)]
        [InlineData(false, true, "replay.cancelled")]
        [InlineData(true, true, "replay.cancelled")]
        [InlineData(false, false, null)]
        public async Task ManagedRoute_APreparationThatOnlyItsRouteEnded_SaysSo_ButTheCallersCancellationWins(
            bool routeEnds, bool callerCancels, string code)
        {
            string capture = ReplayCaptures.WriteSaz(
                _directory, "capture.saz", new CapturedExchange("GET", "http://127.0.0.1:8081/"));
            Assert.True(ReplaySelection.TryParse("1", out ReplaySelection selection));
            var route = new ScriptedRoute();
            using ManagedReplayRouteLease lease = route.State.Acquire();
            using var caller = new CancellationTokenSource();
            var operation = new ReplayOperation
            {
                CaptureReaderFactory = () =>
                {
                    if (callerCancels)
                    {
                        caller.Cancel();
                    }

                    if (routeEnds)
                    {
                        route.State.Invalidate();
                    }

                    return new AnalyzeCaptureOperation();
                },
            };

            ReplayOperation.PreparedRun prepared = await operation.PrepareRunAsync(
                new ReplayRequest(
                    ReplaySource.FromFile(capture, selection),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                caller.Token);

            if (code == null)
            {
                Assert.Null(prepared.Failure);
            }
            else
            {
                OperationDiagnostic diagnostic = Assert.Single(prepared.Failure.Diagnostics);
                Assert.Equal(
                    (OperationOutcome.Cancelled, code, OperationDiagnosticSeverity.Info),
                    (prepared.Failure.Outcome, diagnostic.Code, diagnostic.Severity));
            }

            Assert.Empty(route.Opened);
        }

        // Refused as invalid, never closed: before preparation, or between it and execution, as the command line executes
        // once it has reserved its output. Nothing is sent.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManagedRoute_ThatEndedBeforeTheRunWasAdmitted_RefusesItAsInvalid(bool afterPreparing)
        {
            var route = new ScriptedRoute();
            using ManagedReplayRouteLease lease = route.State.Acquire();
            int senders = 0;
            var operation = new ReplayOperation
            {
                OwnSenderFactory = _ =>
                {
                    senders++;
                    return Answering();
                },
            };
            var request = new ReplayRequest(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease)));

            OperationResult<ReplayResult> result;
            if (afterPreparing)
            {
                ReplayOperation.PreparedRun prepared = await operation.PrepareRunAsync(request, CancellationToken.None);
                Assert.Null(prepared.Failure);
                route.State.Invalidate();
                result = await operation.ExecuteAsync(prepared, null, OperationContext.None, CancellationToken.None);
            }
            else
            {
                route.State.Invalidate();
                result = await operation.ExecuteAsync(request, OperationContext.None, CancellationToken.None);
            }

            Assert.Equal(
                (OperationOutcome.InvalidInput, ReplayOperation.ManagedRouteInvalidCode),
                (result.Outcome, Assert.Single(result.Diagnostics).Code));
            Assert.Equal(0, senders);
            Assert.Empty(route.Opened);
        }

        [Fact]
        public async Task ManagedRoute_RefusesAReleasedLeaseBeforeCreatingASender()
        {
            var route = new ScriptedRoute();
            ManagedReplayRouteLease lease = route.State.Acquire();
            lease.Dispose();
            int senders = 0;
            var operation = new ReplayOperation
            {
                OwnSenderFactory = _ =>
                {
                    senders++;
                    return Answering();
                },
            };

            OperationResult<ReplayResult> result = await operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(ReplayOperation.ManagedRouteInvalidCode, result.Diagnostics.Single().Code);
            Assert.Equal(0, senders);
            Assert.Empty(route.Opened);
        }

        [Fact]
        public void ManagedRoute_CannotBeBuiltForANonLoopbackProxy()
        {
            Assert.Throws<ArgumentException>(() =>
                new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), Proxy("http://proxy.test:8080"), new ScriptedRoute().Opener));
        }

        [Fact]
        public async Task ManagedRoute_RefusesRequestsForItsOwnListenerBeforeCreatingASender()
        {
            var route = new ScriptedRoute(listenAddress: IPAddress.Any);
            using ManagedReplayRouteLease lease = route.State.Acquire();
            int senders = 0;
            var operation = new ReplayOperation
            {
                OwnSenderFactory = _ =>
                {
                    senders++;
                    return Answering();
                },
            };

            OperationResult<ReplayResult> result = await operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8080/loop" }),
                    new ReplayOptions(AllowManagedProxy: true, Transport: new ReplayTransportOptions(ManagedRoute: lease))),
                OperationContext.None,
                CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(ReplayOperation.ManagedRouteLoopCode, result.Diagnostics.Single().Code);
            Assert.Equal(0, senders);
            Assert.Empty(route.Opened);
        }

        // Never the caller's proxy, a connect-to endpoint, a client certificate, Windows authentication or HTTP/2 only, and
        // only HTTP origins named by a loopback IP; each is refused before sending, whatever the consents.
        [Theory]
        [InlineData("proxy", "http://127.0.0.1:8081/", ReplayOperation.ManagedRouteInvalidCode)]
        [InlineData("connect-to", "http://127.0.0.1:8081/", ReplayOperation.ManagedRouteUnsupportedCode)]
        [InlineData("client-cert", "https://127.0.0.1:8081/", ReplayOperation.ManagedRouteUnsupportedCode)]
        [InlineData("windows-auth", "https://127.0.0.1:8081/", ReplayOperation.ManagedRouteUnsupportedCode)]
        [InlineData("http2", "http://127.0.0.1:8081/", ReplayOperation.ManagedRouteUnsupportedCode)]
        [InlineData("none", "https://127.0.0.1:8081/", ReplayOperation.ManagedRouteScopeCode)]
        [InlineData("none", "http://localhost:8081/", ReplayOperation.ManagedRouteScopeCode)]
        [InlineData("none", "http://example.test/", ReplayOperation.ManagedRouteScopeCode)]
        [InlineData("none", "http://10.0.0.1:8081/", ReplayOperation.ManagedRouteScopeCode)]
        [InlineData("none", "http://[::ffff:127.0.0.1]:8081/", ReplayOperation.ManagedRouteScopeCode)]
        [InlineData("none", "http://[::1]:8081/", null)]
        [InlineData("none", "http://127.1.2.3:8081/", null)]
        public async Task ManagedRoute_CarriesOnlyWhatACaptureReceives_ToLoopbackHttpOrigins(
            string setting, string url, string code)
        {
            var route = new ScriptedRoute(ScriptedConnection.Answering(Ok("managed")));
            using ManagedReplayRouteLease lease = route.State.Acquire();
            Assert.True(ReplayClientCertificate.TryParse(new string('A', 40), out ReplayClientCertificate certificate));
            var managed = new ReplayTransportOptions(ManagedRoute: lease);
            ReplayTransportOptions transport = setting switch
            {
                "proxy" => managed with { Proxy = Proxy("http://127.0.0.1:3128") },
                "connect-to" => managed with { ConnectTo = Endpoint("127.0.0.1:443") },
                "client-cert" => managed with { ClientCertificate = certificate },
                "windows-auth" => managed with { WindowsAuth = true },
                "http2" => managed with { HttpVersion = ReplayHttpVersion.Http2 },
                _ => managed,
            };
            int senders = 0;
            var operation = new ReplayOperation
            {
                SenderFactory = () =>
                {
                    senders++;
                    return Answering();
                },
                OwnSenderFactory = setup =>
                {
                    senders++;
                    return new ReplaySender(setup);
                },
            };
            Uri origin = new Uri(url);
            var allowed = ReplayCredentialOrigin.TryParse(origin.GetLeftPart(UriPartial.Authority), out ReplayCredentialOrigin parsed)
                ? parsed
                : null;

            OperationResult<ReplayResult> result = await operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = url }),
                    new ReplayOptions(
                        AllowConnectTo: true,
                        AllowProxy: true,
                        AllowClientCertificate: allowed,
                        AllowWindowsAuth: allowed,
                        AllowManagedProxy: true,
                        Transport: transport)),
                OperationContext.None,
                CancellationToken.None);

            if (code != null)
            {
                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(code, result.Diagnostics.Single().Code);
                Assert.Equal(0, senders);
                Assert.Empty(route.Opened);
            }
            else
            {
                Assert.Equal(ReplayOutcome.Completed, Assert.Single(result.Value.Items).Outcome);
                Assert.Equal((1, 1), (senders, route.Opened.Count));
            }
        }

        // Connections go into the proxy's current run as the capture's own process; a stop invalidates the route first.
        [Fact]
        public async Task CaptureController_ProvidesALoopbackRouteAndInvalidatesItBeforeStop()
        {
            using X509Certificate2 certificate = _authority.Issue("xmat-managed-proxy.test");
            await using var capture = await LiveProxyCapture.StartAsync(certificate);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();

            Assert.NotNull(lease);
            Assert.NotEqual(Guid.Empty, lease.CaptureId);
            Assert.Equal(capture.Proxy.RunId, lease.RunId);
            Assert.Equal($"http://127.0.0.1:{capture.Port}", lease.Proxy.ToString());
            Assert.True(lease.IsCurrent);
            ManagedReplayStream stream = await lease.OpenStreamAsync(
                new ManagedReplayHop("GET", new Uri("http://127.0.0.1:9/"), Guid.NewGuid(), 0), client: null, CancellationToken.None);
            Assert.Equal(1, capture.Proxy.ManagedConnections.ActiveCount);

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.False(lease.IsCurrent);
            Assert.True(lease.CancellationToken.IsCancellationRequested);
            Assert.True(stream.IsClosed);
            Assert.Equal(0, capture.Proxy.ManagedConnections.ActiveCount);
            await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(new byte[1]).AsTask());
            stream.Dispose();
        }

        // The run's own sender is disposed when the run ends, whether it completed or was cancelled.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheRunsOwnSender_IsDisposedWhenTheRunEnds(bool cancel)
        {
            var handler = new TrackingHandler(hang: cancel);
            var operation = new ReplayOperation
            {
                OwnSenderFactory = setup => new ReplaySender(new HttpMessageInvoker(handler), ownsInvoker: true, setup),
            };
            using var cancellation = new CancellationTokenSource();

            Task<OperationResult<ReplayResult>> running = operation.ExecuteAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = $"http://{Host}/" }),
                    new ReplayOptions(AllowProxy: true, Transport: new ReplayTransportOptions(Proxy: Proxy("http://127.0.0.1:9")))),
                OperationContext.None,
                cancellation.Token);
            if (cancel)
            {
                await handler.Sending.WaitAsync(TimeSpan.FromSeconds(10));
                cancellation.Cancel();
            }

            OperationResult<ReplayResult> result = await running;

            Assert.Equal(cancel ? OperationOutcome.Cancelled : OperationOutcome.Succeeded, result.Outcome);
            Assert.True(handler.Disposed);
        }

        // With permission, an http request goes to the proxy whole, in absolute form, its credentials and body included,
        // and a loopback URL too: never to the server directly. The record is the request as replay built it.
        [Fact]
        public async Task AnHttpRequest_GoesToTheProxyWhole_EvenForALoopbackUrl()
        {
            await using var origin = new LoopbackHttpServer(_ => LoopbackResponse.Ok("direct"));
            await using var proxy = new LoopbackProxy(_ => new ProxyAnswer.Respond(LoopbackResponse.Ok("via proxy")));
            using var sender = new ReplaySender(new ReplaySenderSetup(Proxy: Proxy(proxy.Url)));

            ReplayExchange exchange = await sender.SendAsync(CanaryDraft(origin.Origin + "/item?q=1"), Options(), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Completed, 200, null), (exchange.Outcome, exchange.StatusCode, exchange.Code));
            Assert.Equal("via proxy"u8.ToArray(), exchange.Response.Body);
            Assert.Equal("POST /item?q=1 HTTP/1.1", exchange.Request.StartLine);
            Assert.Equal(0, origin.Connections);
            LoopbackRequest received = Assert.Single(proxy.Requests);
            Assert.Equal(("POST", origin.Origin + "/item?q=1"), (received.Method, received.Target));
            Assert.Equal(
                ($"Bearer {Canary}", $"session={Canary}", Canary, $"{Canary}-agent"),
                (received.Header("Authorization"), received.Header("Cookie"), received.Header("X-Secret"), received.Header("User-Agent")));
            Assert.Equal(Encoding.ASCII.GetBytes(Canary + "-body"), received.Body);
            Assert.Null(received.Header("Proxy-Authorization"));
        }

        // An https request goes through a CONNECT tunnel, with TLS to the server inside it. The proxy reads the
        // destination's host and port and the request's User-Agent, and no other header or byte of the request: the
        // canary appears once in everything that it read, in that User-Agent.
        [Fact]
        public async Task AnHttpsRequest_ShowsTheProxyOnlyTheHostPortAndUserAgent()
        {
            using X509Certificate2 certificate = _authority.Issue(Host);
            await using var origin = new LoopbackHttpServer(_ => LoopbackResponse.Ok("secure"), new LoopbackTls(certificate));
            await using var proxy = new LoopbackProxy(_ => new ProxyAnswer.Tunnel(origin.Port));
            using ReplaySender sender = Trusting(Proxy(proxy.Url));

            ReplayExchange exchange = await sender.SendAsync(CanaryDraft($"https://{Host}:{origin.Port}/item"), Options(), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Completed, 200), (exchange.Outcome, exchange.StatusCode));
            await proxy.DisposeAsync();
            LoopbackRequest connect = Assert.Single(proxy.Requests);
            Assert.Equal(("CONNECT", $"{Host}:{origin.Port}"), (connect.Method, connect.Target));
            Assert.Equal(
                new[] { $"Host: {Host}:{origin.Port}", $"User-Agent: {Canary}-agent" },
                connect.Headers.Select(header => header.Key + ": " + header.Value));
            Assert.Equal(1, Occurrences(proxy.ReceivedText, Canary));
            Assert.Equal(new[] { Host }, origin.ServerNames);
            LoopbackRequest arrived = Assert.Single(origin.Requests);
            Assert.Equal(($"Bearer {Canary}", "/item"), (arrived.Header("Authorization"), arrived.Target));
        }

        // A proxy that intercepts HTTPS with a certificate that this PC does not trust fails the send, as a server would:
        // the server's certificate is checked as without a proxy (on Windows, once the handshake ends), so the request
        // never leaves this PC: the proxy reads no request inside the TLS, and no canary but the CONNECT's User-Agent.
        [Fact]
        public async Task AnInterceptingProxy_ThatThisPcDoesNotTrust_FailsTheSend()
        {
            using var interceptor = new TestCertificateAuthority();
            using X509Certificate2 forged = interceptor.Issue(Host);
            await using var origin = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            await using var proxy = new LoopbackProxy(
                _ => new ProxyAnswer.Intercept(new LoopbackTls(forged), LoopbackResponse.Ok("forged")));
            using var sender = new ReplaySender(new ReplaySenderSetup(Proxy: Proxy(proxy.Url)));

            ReplayExchange exchange = await sender.SendAsync(CanaryDraft($"https://{Host}:{origin.Port}/item"), Options(), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Failed, ReplaySender.SendFailedCode), (exchange.Outcome, exchange.Code));
            Assert.Null(exchange.Response);
            await proxy.DisposeAsync();
            Assert.Empty(proxy.Intercepted);
            Assert.Equal(1, Occurrences(proxy.ReceivedText, Canary));
            Assert.Equal(0, origin.Connections);
        }

        // A proxy that intercepts HTTPS with a certificate that this PC trusts receives the whole request, and it,
        // not XMAT, decides whether the server is genuine. Here it answers in the server's place.
        [Fact]
        public async Task AnInterceptingProxy_ThatThisPcTrusts_ReceivesTheWholeRequest()
        {
            using X509Certificate2 forged = _authority.Issue(Host);
            await using var proxy = new LoopbackProxy(
                _ => new ProxyAnswer.Intercept(new LoopbackTls(forged), LoopbackResponse.Ok("from the proxy")));
            using ReplaySender sender = Trusting(Proxy(proxy.Url));

            ReplayExchange exchange = await sender.SendAsync(CanaryDraft($"https://{Host}/item"), Options(), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Completed, 200), (exchange.Outcome, exchange.StatusCode));
            Assert.Equal("from the proxy"u8.ToArray(), exchange.Response.Body);
            await proxy.DisposeAsync();
            LoopbackRequest inside = Assert.Single(proxy.Intercepted);
            Assert.Equal(($"Bearer {Canary}", $"session={Canary}"), (inside.Header("Authorization"), inside.Header("Cookie")));
            Assert.Equal(Encoding.ASCII.GetBytes(Canary + "-body"), inside.Body);
        }

        // XMAT never authenticates to a proxy. A 407, as the answer to an http request, to the CONNECT of an
        // https one, or inside its tunnel, is replay.proxy.auth-required: no response or status is kept for it, nothing is
        // retried, and no proxy credentials are ever sent, whichever schemes the proxy offers.
        [Theory]
        [InlineData("http")]
        [InlineData("connect")]
        [InlineData("tunnel")]
        public async Task A407_IsAuthRequired_NeverAnsweredOrRetried(string where)
        {
            var challenge = new LoopbackResponse(
                407,
                "Proxy Authentication Required",
                "Proxy-Authenticate: Negotiate\r\nProxy-Authenticate: NTLM\r\nProxy-Authenticate: Basic realm=\"proxy\"\r\n",
                Encoding.ASCII.GetBytes(Canary + "-page"));
            using X509Certificate2 forged = _authority.Issue(Host);
            await using var origin = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            await using var proxy = new LoopbackProxy(_ => where == "tunnel"
                ? new ProxyAnswer.Intercept(new LoopbackTls(forged), challenge)
                : new ProxyAnswer.Respond(challenge));
            using ReplaySender sender = Trusting(Proxy(proxy.Url));
            string url = where == "http" ? origin.Origin + "/item" : $"https://{Host}:{origin.Port}/item";

            ReplayExchange exchange = await sender.SendAsync(
                new RequestReplayDraft { Url = url }, Options(maxRedirects: 3), CancellationToken.None);

            Assert.Equal(
                (ReplayOutcome.Failed, ReplaySender.ProxyAuthRequiredCode, 0, (ReplayMessage)null, (Exception)null),
                (exchange.Outcome, exchange.Code, exchange.StatusCode, exchange.Response, exchange.Error));
            await proxy.DisposeAsync();
            Assert.Single(proxy.Requests);
            Assert.Equal(where == "tunnel" ? 1 : 0, proxy.Intercepted.Count);
            Assert.All(proxy.Requests.Concat(proxy.Intercepted), request => Assert.Null(request.Header("Proxy-Authorization")));
            Assert.Equal(0, origin.Connections);
        }

        // Without a proxy, a 407 is the server's response, like any other status.
        [Fact]
        public async Task A407WithoutAProxy_IsTheServersResponse()
        {
            await using var server = new LoopbackHttpServer(_ => new LoopbackResponse(
                407, "Proxy Authentication Required", "Proxy-Authenticate: Basic realm=\"server\"\r\n"));
            using var sender = new ReplaySender();

            ReplayExchange exchange = await sender.SendAsync(new RequestReplayDraft { Url = server.Origin + "/" }, Options(), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Completed, 407, null), (exchange.Outcome, exchange.StatusCode, exchange.Code));
            Assert.NotNull(exchange.Response);
        }

        // A server's own authentication challenge through the proxy is the result, as without one: never answered with the
        // user's Windows credentials.
        [Fact]
        public async Task AServersChallenge_ThroughTheProxy_IsTheResult()
        {
            await using var proxy = new LoopbackProxy(_ => new ProxyAnswer.Respond(new LoopbackResponse(
                401, "Unauthorized", "WWW-Authenticate: Negotiate\r\nWWW-Authenticate: NTLM\r\n")));
            using var sender = new ReplaySender(new ReplaySenderSetup(Proxy: Proxy(proxy.Url)));

            ReplayExchange exchange = await sender.SendAsync(new RequestReplayDraft { Url = $"http://{Host}/" }, Options(), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Completed, 401, null), (exchange.Outcome, exchange.StatusCode, exchange.Code));
            await proxy.DisposeAsync();
            Assert.Null(Assert.Single(proxy.Requests).Header("Authorization"));
        }

        // A proxy that answers the CONNECT with another status than 200 refused the tunnel; one that closes the
        // connection without an answer is reported as the runtime reports it, a failed send.
        [Theory]
        [InlineData(true, ReplaySender.ProxyTunnelFailedCode)]
        [InlineData(false, ReplaySender.SendFailedCode)]
        public async Task ATunnelThatTheProxyRefuses_Fails(bool answered, string code)
        {
            await using var proxy = new LoopbackProxy(_ => answered
                ? new ProxyAnswer.Respond(new LoopbackResponse(502, "Bad Gateway"))
                : new ProxyAnswer.Close());
            using var sender = new ReplaySender(new ReplaySenderSetup(Proxy: Proxy(proxy.Url)));

            ReplayExchange exchange = await sender.SendAsync(new RequestReplayDraft { Url = $"https://{Host}/" }, Options(), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Failed, code, 0), (exchange.Outcome, exchange.Code, exchange.StatusCode));
            Assert.Null(exchange.Response);
        }

        // A proxy that cannot be reached fails the send; nothing falls back to sending directly. The proxy's port is held,
        // bound and never listening, for the whole test, so no other program can take it in the meantime.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AProxyThatCannotBeReached_IsUnreachable_AndNothingGoesDirect(bool https)
        {
            await using var origin = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using Socket refusing = RefusingPort(out int port);
            using var sender = new ReplaySender(new ReplaySenderSetup(Proxy: Proxy($"http://127.0.0.1:{port}")));

            ReplayExchange exchange = await sender.SendAsync(
                new RequestReplayDraft { Url = https ? $"https://{Host}:{origin.Port}/" : origin.Origin + "/" },
                Options(),
                CancellationToken.None);

            Assert.Equal((ReplayOutcome.Failed, ReplaySender.ProxyUnreachableCode), (exchange.Outcome, exchange.Code));
            Assert.Equal(0, origin.Connections);
        }

        // A redirect that is followed goes through the proxy too, never directly.
        [Fact]
        public async Task ARedirectThatIsFollowed_GoesThroughTheProxyToo()
        {
            await using var origin = new LoopbackHttpServer(_ => LoopbackResponse.Ok("direct"));
            await using var proxy = new LoopbackProxy(request => new ProxyAnswer.Respond(
                request.Target.EndsWith("/a", StringComparison.Ordinal) ? LoopbackResponse.Redirect(302, "/b") : LoopbackResponse.Ok("b")));
            using var sender = new ReplaySender(new ReplaySenderSetup(Proxy: Proxy(proxy.Url)));

            ReplayExchange exchange = await sender.SendAsync(
                new RequestReplayDraft { Url = origin.Origin + "/a" }, Options(maxRedirects: 1), CancellationToken.None);

            Assert.Equal((ReplayOutcome.Completed, 200, 1), (exchange.Outcome, exchange.StatusCode, exchange.Redirects));
            Assert.Equal(new[] { origin.Origin + "/a", origin.Origin + "/b" }, proxy.Requests.Select(request => request.Target));
            Assert.Equal(0, origin.Connections);
        }

        private static ReplaySendOptions Options(int maxRedirects = 0) =>
            new(TimeSpan.FromSeconds(10), ReplaySendOptions.DefaultMaxResponseBytes, maxRedirects);

        private static ReplayProxy Proxy(string text)
        {
            Assert.True(ReplayProxy.TryParse(text, out ReplayProxy proxy));
            return proxy;
        }

        private static ReplayConnectTo Endpoint(string text)
        {
            Assert.True(ReplayConnectTo.TryParse(text, out ReplayConnectTo target));
            return target;
        }

        // A POST whose credentials, cookie, secret header, User-Agent and body each carry the canary.
        private static RequestReplayDraft CanaryDraft(string url)
        {
            var draft = new RequestReplayDraft
            {
                Method = "POST",
                Url = url,
                HeadersText = $"Authorization: Bearer {Canary}\r\nCookie: session={Canary}\r\nX-Secret: {Canary}\r\n" +
                    $"User-Agent: {Canary}-agent\r\nContent-Type: text/plain",
            };
            draft.SetBodyBytes(Encoding.ASCII.GetBytes(Canary + "-body"));
            return draft;
        }

        // A proxy sender built as XMAT builds it, which also trusts this test's root, as a PC trusts a root it installed.
        private ReplaySender Trusting(ReplayProxy proxy)
        {
            var setup = new ReplaySenderSetup(Proxy: proxy);
            SocketsHttpHandler handler = ReplaySender.CreateHandler(setup);
            _authority.Trust(handler);
            return new ReplaySender(new HttpMessageInvoker(handler), ownsInvoker: true, setup);
        }

        private static ReplaySender Answering() =>
            new(new HttpMessageInvoker(new TrackingHandler(hang: false)), ownsInvoker: true);

        private static string Ok(string body) =>
            $"HTTP/1.1 200 OK\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\n\r\n{body}";

        private static ManagedReplayRouteException Busy() => new(ReplayOperation.ManagedRouteBusyCode);

        private static int Occurrences(string text, string value)
        {
            int count = 0;
            for (int index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + 1, StringComparison.Ordinal))
            {
                count++;
            }

            return count;
        }

        // A loopback port that refuses every connection for as long as the caller holds the socket: bound, exclusively, so
        // that no other program can take the port, and never listening.
        private static Socket RefusingPort(out int port)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            try
            {
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                port = ((IPEndPoint)socket.LocalEndPoint).Port;
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        // Answers 200 without any network, or waits until the send is cancelled; records its disposal.
        private sealed class TrackingHandler(bool hang) : HttpMessageHandler
        {
            private readonly TaskCompletionSource _sending = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Sending => _sending.Task;

            internal bool Disposed { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                _sending.TrySetResult();
                if (hang)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("ok"u8.ToArray()) };
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        // Answers 200 once the test releases it, whatever the send's cancellation says until then.
        private sealed class GatedHandler : HttpMessageHandler
        {
            private readonly TaskCompletionSource _sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Sending => _sending.Task;

            internal void Release() => _released.TrySetResult();

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                _sending.TrySetResult();
                await _released.Task;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("ok"u8.ToArray()) };
            }
        }

        // Each opened connection is the next of CONNECTIONS, recorded with its hop; with none left, opening fails. Its
        // proxy http://127.0.0.1:8080 listens on LISTENADDRESS (its own address by default).
        private sealed class ScriptedRoute
        {
            private readonly object _gate = new();
            private readonly Queue<ScriptedConnection> _connections;
            private readonly List<(ManagedReplayHop Hop, ScriptedConnection Connection)> _opened = new();

            internal ScriptedRoute(params ScriptedConnection[] connections)
                : this((IPAddress)null, connections)
            {
            }

            internal ScriptedRoute(IPAddress listenAddress, params ScriptedConnection[] connections)
            {
                _connections = new Queue<ScriptedConnection>(connections);
                State = new ManagedReplayRouteState(
                    Guid.NewGuid(), Guid.NewGuid(), Proxy("http://127.0.0.1:8080"), Opener, listenAddress);
            }

            internal ManagedReplayRouteState State { get; }

            internal ManagedReplayOpener Opener => OpenAsync;

            internal List<(ManagedReplayHop Hop, ScriptedConnection Connection)> Opened
            {
                get
                {
                    lock (_gate)
                    {
                        return _opened.ToList();
                    }
                }
            }

            private ValueTask<ManagedReplayStream> OpenAsync(
                ManagedReplayHop hop, ClientProcessInfo client, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (!_connections.TryDequeue(out ScriptedConnection connection))
                    {
                        throw new InvalidOperationException("The scripted route has no connection left to open.");
                    }

                    _opened.Add((hop, connection));
                    return ValueTask.FromResult<ManagedReplayStream>(connection);
                }
            }
        }

        // ANSWER gets each attempt's hop and prior count and returns a connection or throws; every attempt is recorded.
        private sealed class CrowdedRoute
        {
            private readonly object _gate = new();
            private readonly List<ManagedReplayHop> _attempts = new();
            private readonly Func<ManagedReplayHop, int, ValueTask<ManagedReplayStream>> _answer;

            internal CrowdedRoute(Func<ManagedReplayHop, int, ValueTask<ManagedReplayStream>> answer)
            {
                _answer = answer;
                State = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), Proxy("http://127.0.0.1:8080"), OpenAsync);
            }

            internal ManagedReplayRouteState State { get; }

            internal List<ManagedReplayHop> Attempts
            {
                get
                {
                    lock (_gate)
                    {
                        return _attempts.ToList();
                    }
                }
            }

            private ValueTask<ManagedReplayStream> OpenAsync(
                ManagedReplayHop hop, ClientProcessInfo client, CancellationToken cancellationToken)
            {
                int earlier;
                lock (_gate)
                {
                    earlier = _attempts.Count(attempt => attempt.Hop == hop.Hop);
                    _attempts.Add(hop);
                }

                return _answer(hop, earlier);
            }
        }

        // Keeps what the replay writes and answers with its response, then the end; a silent one never answers until
        // aborted. Refusal is the verdict it reports; Abort fails pending and later reads and writes.
        private sealed class ScriptedConnection : ManagedReplayStream
        {
            private readonly object _gate = new();
            private readonly byte[] _response;
            private readonly ManagedReplayRefusal? _refusal;
            private readonly MemoryStream _request = new();
            private readonly TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _read;
            private int _disposed;

            private ScriptedConnection(byte[] response, ManagedReplayRefusal? refusal)
            {
                _response = response;
                _refusal = refusal;
            }

            internal static ScriptedConnection Answering(string response, ManagedReplayRefusal? refusal = null) =>
                new(Encoding.ASCII.GetBytes(response), refusal);

            internal static ScriptedConnection Silent() => new(null, null);

            internal string Request
            {
                get
                {
                    lock (_gate)
                    {
                        return Encoding.ASCII.GetString(_request.GetBuffer(), 0, (int)_request.Length);
                    }
                }
            }

            internal Task Written => _written.Task;

            internal bool Aborted => _aborted.Task.IsCompleted;

            internal bool Disposed => Volatile.Read(ref _disposed) != 0;

            internal override ManagedReplayRefusal? Refusal => _refusal;

            internal override bool IsClosed => Aborted || Disposed;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            internal override void Abort() => _aborted.TrySetResult();

            public override void Flush()
            {
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_response is not { } response)
                {
                    await _aborted.Task.WaitAsync(cancellationToken);
                    throw new IOException("The scripted connection was aborted.");
                }

                if (Aborted)
                {
                    throw new IOException("The scripted connection was aborted.");
                }

                lock (_gate)
                {
                    int count = Math.Min(buffer.Length, response.Length - _read);
                    response.AsSpan(_read, count).CopyTo(buffer.Span);
                    _read += count;
                    return count;
                }
            }

            public override void Write(byte[] buffer, int offset, int count) =>
                WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Aborted)
                {
                    throw new IOException("The scripted connection was aborted.");
                }

                lock (_gate)
                {
                    _request.Write(buffer.Span);
                }

                _written.TrySetResult();
                return ValueTask.CompletedTask;
            }

            protected override void Dispose(bool disposing)
            {
                Interlocked.Exchange(ref _disposed, 1);
                base.Dispose(disposing);
            }
        }
    }
}
