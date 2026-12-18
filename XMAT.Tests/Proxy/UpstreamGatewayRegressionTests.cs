// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Http;
using XMAT.DataAbstractionLayer;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed partial class UpstreamGatewayRegressionTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GatewayWebSocket_WsAndWssExchangeMessagesBothWays(bool secure)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = secure ? authority.Issue(address: IPAddress.Loopback) : null;
            var receivedByOrigin = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var originCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                async context =>
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                    timeout.CancelAfter(Deadline);
                    using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                    await socket.SendAsync("from-origin"u8.ToArray(), WebSocketMessageType.Text, true, timeout.Token);
                    string message = await ReceiveTextAsync(socket, timeout.Token);
                    receivedByOrigin.TrySetResult(message);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "complete", timeout.Token);
                    originCompleted.TrySetResult();
                },
                useTls: secure,
                useWebSockets: true,
                certificate: certificate).WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            await using var harness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway, certificatePolicy: secure ? authority.Policy : null)).WaitAsync(Deadline);
            using var client = harness.CreateWebSocket();
            var uri = new Uri($"{(secure ? "wss" : "ws")}://127.0.0.1:{origin.Port}/socket");

            await client.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
            Assert.Equal("from-origin", await ReceiveTextAsync(client, CancellationToken.None).WaitAsync(Deadline));
            await client.SendAsync(
                new ArraySegment<byte>("from-client"u8.ToArray()),
                WebSocketMessageType.Text,
                true,
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal("from-client", await receivedByOrigin.Task.WaitAsync(Deadline));
            await originCompleted.Task.WaitAsync(Deadline);
        }

        [Fact]
        public async Task GatewayPlainWebSocketConnectUsesUpstreamEgress()
        {
            await using LoopbackOrigin origin =
                await LoopbackOrigin.StartAsync(EchoOneWebSocketAsync, useWebSockets: true).WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            await using var harness =
                await RegressionProxyHarness.StartAsync(CreateUpstreamEgress(gateway)).WaitAsync(Deadline);
            ClientRequest captured = null;
            harness.Proxy.ReceivedWebRequest += (_, args) =>
            {
                if (args.Request.Path == "/gateway-plain")
                {
                    captured = args.Request;
                }
            };
            using ClientWebSocket client = harness.CreateWebSocket();
            var uri = new Uri($"ws://127.0.0.1:{origin.Port}/gateway-plain");

            await client.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
            await client.SendAsync(
                new ArraySegment<byte>("through-gateway"u8.ToArray()),
                WebSocketMessageType.Text,
                true,
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(
                "through-gateway"u8.ToArray(),
                await ReceiveMessageAsync(client, CancellationToken.None).WaitAsync(Deadline));
            Assert.NotNull(captured);
            Assert.Equal(Uri.UriSchemeHttp, captured.Scheme);
            Assert.Equal(EgressProvenance.Upstream, captured.Egress);
            Assert.NotEmpty(gateway.Requests);
            Assert.Single(origin.Requests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GatewayConnectRejectsItsIncomingViaMarkerAfterPolicy(bool policyRemovesVia)
        {
            await using var gateway = new LoopbackGateway(
                _ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.OK, "wrong")));
            UpstreamCaptureEgress egress = CreateUpstreamEgress(gateway);
            string marker = await ObserveGatewayMarkerAsync(egress, gateway);
            int gatewayRequests = gateway.Requests.Count;
            int policyCalls = 0;
            await using var harness = await RegressionProxyHarness.StartAsync(egress, proxy =>
            {
                proxy.SslConnectionRequestPolicyAsync = (args, _) =>
                {
                    Interlocked.Increment(ref policyCalls);
                    if (policyRemovesVia)
                    {
                        args.Request.Headers.Remove("Via");
                    }
                    return Task.FromResult(true);
                };
            }).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request = Encoding.ASCII.GetBytes(
                "CONNECT origin.invalid:443 HTTP/1.1\r\n" + "Host: origin.invalid:443\r\n" + $"Via: {marker}\r\n\r\n");

            await stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            RequestHead response = await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 508 ", Encoding.ASCII.GetString(response.Bytes), StringComparison.Ordinal);
            Assert.Equal(1, policyCalls);
            Assert.Equal(gatewayRequests, gateway.Requests.Count);
            Assert.Contains(harness.Logs, entry => entry.Message.Contains("gateway.loop", StringComparison.Ordinal));
            Assert.DoesNotContain(
                harness.Logs,
                entry => entry.Message.Contains("own listener", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task GatewayConnectRejectsViaMarkerAddedByPolicy()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            UpstreamCaptureEgress egress = CreateUpstreamEgress(gateway);
            string marker = await ObserveGatewayMarkerAsync(egress, gateway);
            int gatewayRequests = gateway.Requests.Count;
            int originRequests = origin.Requests.Count;
            await using var harness = await RegressionProxyHarness.StartAsync(egress, proxy =>
            {
                proxy.SslConnectionRequestPolicyAsync = (args, _) =>
                {
                    args.Request.Headers["Via"] = marker;
                    return Task.FromResult(true);
                };
            }).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\n" + $"Host: 127.0.0.1:{origin.Port}\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = Encoding.ASCII.GetString((
                await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline)).Bytes);

            Assert.StartsWith("HTTP/1.1 508 ", response, StringComparison.Ordinal);
            Assert.Equal(gatewayRequests, gateway.Requests.Count);
            Assert.Equal(originRequests, origin.Requests.Count);
        }

        [Fact]
        public async Task GatewayHttp11RejectsViaMarkerAddedByPolicy()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            UpstreamCaptureEgress egress = CreateUpstreamEgress(gateway);
            string marker = await ObserveGatewayMarkerAsync(egress, gateway);
            int gatewayRequests = gateway.Requests.Count;
            int originRequests = origin.Requests.Count;
            await using var harness = await RegressionProxyHarness.StartAsync(egress, proxy =>
            {
                proxy.WebRequestPolicyAsync = (args, _) =>
                {
                    args.Request.Headers["Via"] = marker;
                    return Task.FromResult(true);
                };
            }).WaitAsync(Deadline);
            using HttpClient client = harness.CreateHttpClient();

            using HttpResponseMessage response = await client.GetAsync(
                origin.Url("/policy-added-loop"),
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(HttpStatusCode.LoopDetected, response.StatusCode);
            Assert.Equal(gatewayRequests, gateway.Requests.Count);
            Assert.Equal(originRequests, origin.Requests.Count);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task Connect200GatewayHeaderIsDirectOnlyAndScriptMutable(bool upstream, bool scriptRemovesHeader)
        {
            await using var gateway = upstream
                ? new LoopbackGateway(_ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.OK, "wrong")))
                : null;
            ICaptureEgress egress = upstream ? CreateUpstreamEgress(gateway) : new DirectCaptureEgress();
            bool policySawHeader = false;
            await using var harness = await RegressionProxyHarness.StartAsync(egress, proxy =>
            {
                proxy.WebResponsePolicyAsync = (args, _) =>
                {
                    policySawHeader = args.Response.Headers["FiddlerGateway"] == "Direct";
                    if (scriptRemovesHeader)
                    {
                        args.Response.Headers.Remove("FiddlerGateway");
                    }
                    return Task.FromResult(true);
                };
            }).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request = Encoding.ASCII.GetBytes(
                "CONNECT origin.invalid:443 HTTP/1.1\r\n" + "Host: origin.invalid:443\r\n\r\n");

            await stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = Encoding.ASCII.GetString((
                await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline)).Bytes);

            Assert.Equal(!upstream, policySawHeader);
            Assert.Equal(
                !upstream && !scriptRemovesHeader,
                response.Contains("FiddlerGateway: Direct\r\n", StringComparison.Ordinal));
            if (gateway != null)
            {
                Assert.Empty(gateway.Requests);
            }
        }

        [Fact]
        public async Task GatewayCleartextConnectRejectsViaLoopBeforeEgress()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            UpstreamCaptureEgress egress = CreateUpstreamEgress(gateway);
            string marker = await ObserveGatewayMarkerAsync(egress, gateway);
            int gatewayRequests = gateway.Requests.Count;
            int originRequests = origin.Requests.Count;
            await using var harness = await RegressionProxyHarness.StartAsync(egress).WaitAsync(Deadline);
            ClientRequest captured = null;
            harness.Proxy.ReceivedWebRequest += (_, args) =>
            {
                if (args.Request.Path == "/via-loop")
                {
                    captured = args.Request;
                }
            };
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            using NetworkStream stream = client.GetStream();
            string authority = $"127.0.0.1:{origin.Port}";

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            RequestHead connect = await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline);
            Assert.StartsWith("HTTP/1.1 200 ", Encoding.ASCII.GetString(connect.Bytes), StringComparison.Ordinal);
            Assert.True(connect.Overread.IsEmpty);

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    "GET /via-loop HTTP/1.1\r\n" + $"Host: {authority}\r\n" + $"Via: {marker}\r\n" +
                    "Connection: close\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            RequestHead response = await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 508 ", Encoding.ASCII.GetString(response.Bytes), StringComparison.Ordinal);
            Assert.NotNull(captured);
            Assert.Equal(EgressProvenance.NotForwarded, captured.Egress);
            Assert.Equal(gatewayRequests, gateway.Requests.Count);
            Assert.Equal(originRequests, origin.Requests.Count);
        }

        [Fact]
        public async Task GatewayCleartextConnectUsesUpstreamEgressAndCorrectsScheme()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            await using var harness =
                await RegressionProxyHarness.StartAsync(CreateUpstreamEgress(gateway)).WaitAsync(Deadline);
            ClientRequest connectRequest = null;
            ClientRequest innerRequest = null;
            harness.Proxy.ReceivedSslConnectionRequest += (_, args) => connectRequest = args.Request;
            harness.Proxy.ReceivedWebRequest += (_, args) =>
            {
                if (args.Request.Path == "/gateway-clear")
                {
                    innerRequest = args.Request;
                }
            };
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            using NetworkStream stream = client.GetStream();
            string authority = $"127.0.0.1:{origin.Port}";

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            RequestHead connect = await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline);
            Assert.StartsWith("HTTP/1.1 200 ", Encoding.ASCII.GetString(connect.Bytes), StringComparison.Ordinal);
            Assert.True(connect.Overread.IsEmpty);

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    "GET /gateway-clear HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: close\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            using var received = new MemoryStream();
            await stream.CopyToAsync(received, CancellationToken.None).WaitAsync(Deadline);

            Assert.Contains("origin-ok", Encoding.ASCII.GetString(received.ToArray()), StringComparison.Ordinal);
            GatewayRequest gatewayRequest = Assert.Single(gateway.Requests);
            Assert.Equal($"http://{authority}/gateway-clear", gatewayRequest.Target);
            Assert.NotNull(innerRequest);
            Assert.Equal(EgressProvenance.Upstream, innerRequest.Egress);
            Assert.NotNull(connectRequest);
            Assert.Equal(Uri.UriSchemeHttp, connectRequest.Scheme);
            ObservedRequest originRequest = Assert.Single(origin.Requests);
            IPEndPoint gatewayConnection = Assert.Single(gateway.OriginConnections);
            Assert.Equal(gatewayConnection, originRequest.RemoteEndPoint);
        }

        [Fact]
        public async Task GatewayConnectionHandshakeDeadlineReturns504WithoutDirectFallback()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var gateway = new TlsHandshakeStallGateway();
            Assert.True(
                UpstreamGatewayConfiguration.TryCreate(
                    gateway.Url,
                    GatewayAuthenticationKind.None,
                    null,
                    1,
                    out UpstreamGatewayConfiguration configuration,
                    out GatewayConfigurationFailure failure),
                failure.ToString());
            var egress = new UpstreamCaptureEgress(
                configuration,
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            await using var harness = await RegressionProxyHarness.StartAsync(egress).WaitAsync(Deadline);
            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{harness.Port}"),
                UseProxy = true,
            };
            using var client = new HttpClient(handler)
            {
                Timeout = Deadline,
            };
            var elapsed = Stopwatch.StartNew();

            using HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{origin.Port}/deadline");
            elapsed.Stop();

            Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
            await gateway.Accepted.WaitAsync(Deadline);
            Assert.Equal(1, gateway.Connections);
            Assert.Empty(origin.Requests);
            Assert.InRange(elapsed.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(10));
            Assert.Contains(
                harness.Logs,
                entry => entry.Message.Contains(
                    "The request failed on the configured gateway route " + "(gateway.deadline).",
                    StringComparison.Ordinal));
        }

        [Fact]
        public async Task GatewayBufferedMidExchangeFailureWritesOne502WithoutFallback()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            byte[] partial = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" + "Content-Length: 64\r\n" + "Connection: close\r\n\r\n" + "partial");
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Respond(partial));
            await using var harness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway)).WaitAsync(Deadline);
            string text = await SendRawHttpRequestAsync(
                harness,
                $"GET http://127.0.0.1:{origin.Port}/partial HTTP/1.1\r\n" + $"Host: 127.0.0.1:{origin.Port}\r\n" +
                "Connection: close\r\n\r\n");

            Assert.StartsWith("HTTP/1.1 502", text, StringComparison.Ordinal);
            Assert.Equal(1, text.Split("HTTP/1.1 ", StringSplitOptions.None).Length - 1);
            Assert.Empty(origin.Requests);
            Assert.Single(gateway.Requests);
            Assert.Contains(
                harness.Logs,
                entry => entry.Message == GatewayRouteDiagnostics.RequestFailed("gateway.response"));
        }

        [Fact]
        public async Task GatewayStreamingMidExchangeFailureWritesNoSecondResponseOrFallback()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            byte[] partial = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" + "Content-Type: text/event-stream\r\n" + "Content-Length: 64\r\n" +
                "Connection: close\r\n\r\n" +
                "data: partial\n\n");
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Respond(partial));
            await using var harness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway)).WaitAsync(Deadline);

            string text = await SendRawHttpRequestAsync(
                harness,
                $"GET http://127.0.0.1:{origin.Port}/stream HTTP/1.1\r\n" + $"Host: 127.0.0.1:{origin.Port}\r\n" +
                "Connection: close\r\n\r\n");

            Assert.StartsWith("HTTP/1.1 200", text, StringComparison.Ordinal);
            Assert.Equal(1, text.Split("HTTP/1.1 ", StringSplitOptions.None).Length - 1);
            Assert.DoesNotContain("HTTP/1.1 502", text, StringComparison.Ordinal);
            Assert.Contains("data: partial", text, StringComparison.Ordinal);
            Assert.Empty(origin.Requests);
            Assert.Single(gateway.Requests);
        }

        [Fact]
        public async Task GatewayMalformedConnectResponseIsADataFreeGatewayFailure()
        {
            const string Canary = "malformed-gateway-response-canary";
            const string Malformed = "not an HTTP response " + Canary + "\r\n\r\n";
            await using var gateway = new LoopbackGateway(
                _ => new GatewayPlan.Respond(Encoding.ASCII.GetBytes(Malformed)));
            UpstreamCaptureEgress egress = CreateUpstreamEgress(gateway);
            Assert.True(OriginAuthority.TryCreate("opaque.example", 443, out OriginAuthority target));

            GatewayEgressException failure =
                await Assert.ThrowsAsync<GatewayEgressException>(
                    () => egress.OpenTunnelAsync(target, CancellationToken.None));

            Assert.Equal(GatewayEgressFailure.InvalidResponse, failure.Failure);
            Assert.DoesNotContain(Canary, failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("not an HTTP response", failure.Message, StringComparison.Ordinal);
            await using var harness =
                await RegressionProxyHarness.StartAsync(egress, ConfigureBypass).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes("CONNECT opaque.example:443 HTTP/1.1\r\n" + "Host: opaque.example:443\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = Encoding.ASCII.GetString((
                await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline)).Bytes);

            Assert.StartsWith("HTTP/1.1 502 ", response, StringComparison.Ordinal);
            Assert.Equal(2, gateway.Requests.Count);
            Assert.DoesNotContain(harness.Logs, entry => entry.Message.Contains(Canary, StringComparison.Ordinal));
            Assert.DoesNotContain(
                harness.Logs,
                entry => entry.Message.Contains("not an HTTP response", StringComparison.Ordinal));
        }

        [Fact]
        public async Task GatewayWebSocket_SequentialUpgradesReleaseCapacity()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                EchoOneWebSocketAsync,
                useWebSockets: true).WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            await using var harness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway)).WaitAsync(Deadline);
            var uri = new Uri($"ws://127.0.0.1:{origin.Port}/sequential");

            for (int index = 0; index < 66; index++)
            {
                using var client = harness.CreateWebSocket();
                await client.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
                byte[] payload = Encoding.ASCII.GetBytes(
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await client.SendAsync(
                    new ArraySegment<byte>(payload),
                    WebSocketMessageType.Text,
                    true,
                    CancellationToken.None).WaitAsync(Deadline);
                Assert.Equal(payload, await ReceiveMessageAsync(client, CancellationToken.None).WaitAsync(Deadline));
                await client.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "done",
                    CancellationToken.None).WaitAsync(Deadline);
            }

            Assert.Equal(66, gateway.Requests.Count);
        }

        [Fact]
        public async Task GatewayWebSocket_CapacitySaturatesThenRecovers()
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                async context =>
                {
                    using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                    await release.Task.WaitAsync(Deadline);
                    socket.Abort();
                },
                useWebSockets: true).WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            await using var harness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway)).WaitAsync(Deadline);
            var uri = new Uri($"ws://127.0.0.1:{origin.Port}/held");
            var held = new List<ClientWebSocket>();
            try
            {
                for (int index = 0; index < 64; index++)
                {
                    ClientWebSocket socket = harness.CreateWebSocket();
                    held.Add(socket);
                    await socket.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
                }

                using (ClientWebSocket refused = harness.CreateWebSocket())
                {
                    await Assert.ThrowsAsync<WebSocketException>(
                        () => refused.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline));
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.HttpStatusCode);
                }

                held[0].Dispose();
                held.RemoveAt(0);
                using ClientWebSocket recovered = harness.CreateWebSocket();
                await recovered.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
            }
            finally
            {
                release.TrySetResult();
                foreach (ClientWebSocket socket in held)
                {
                    socket.Abort();
                    socket.Dispose();
                }
            }
        }

        [Fact]
        public async Task GatewayCapacity_LateLeaseDisposalAfterStopIsHarmless()
        {
            ForceFinalization();
            using var unobserved = new UnobservedExceptionScope();
            await using var gateway = new LoopbackGateway(
                _ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.OK, "held")));
            var egress = CreateUpstreamEgress(gateway);
            HttpResponseMessage response = null;
            try
            {
                response = await egress.SendAsync(
                    new HttpRequestMessage(HttpMethod.Get, "http://late-disposal.invalid/"),
                    HttpCompletionOption.ResponseHeadersRead,
                    CancellationToken.None).WaitAsync(Deadline);
                await egress.DisposeAsync().AsTask().WaitAsync(Deadline);

                Exception disposal = Record.Exception(response.Dispose);
                ForceFinalization();

                Assert.Null(disposal);
                Assert.Empty(unobserved.Exceptions);
            }
            finally
            {
                response?.Dispose();
                await egress.DisposeAsync().AsTask().WaitAsync(Deadline);
            }
        }

        [Fact]
        public async Task GatewayLeaseReadStreamCapabilitiesAreFalseAfterDispose()
        {
            await using var gateway = new LoopbackGateway(
                _ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.OK, "body")));
            await using UpstreamCaptureEgress egress = CreateUpstreamEgress(gateway);
            using HttpResponseMessage response = await egress.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://stream.invalid/"),
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None).WaitAsync(Deadline);
            Stream stream = await response.Content.ReadAsStreamAsync(CancellationToken.None).WaitAsync(Deadline);

            stream.Dispose();

            Assert.False(stream.CanRead);
            Assert.False(stream.CanSeek);
            Assert.False(stream.CanWrite);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WebSocketOrigin401RelaysOriginWithoutBodyMetadata(bool upstream)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                async context =>
                {
                    byte[] body = "denied"u8.ToArray();
                    context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                    context.Response.Headers["X-Origin-Handshake"] = "denied";
                    context.Response.Headers["Origin"] = "https://origin-response.invalid";
                    context.Response.ContentLength = body.Length;
                    await context.Response.Body.WriteAsync(body, context.RequestAborted);
                },
                useTls: true,
                useWebSockets: true,
                certificate: certificate).WaitAsync(Deadline);
            await using var gateway = upstream ? new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port)) : null;
            ICaptureEgress egress = upstream
                ? CreateUpstreamEgress(gateway, certificatePolicy: authority.Policy)
                : new DirectCaptureEgress();
            await using var harness = await RegressionProxyHarness.StartAsync(egress).WaitAsync(Deadline);
            using var client = harness.CreateWebSocket();

            await Assert.ThrowsAsync<WebSocketException>(
                () => client.ConnectAsync(
                    new Uri($"wss://127.0.0.1:{origin.Port}/unauthorized"),
                    CancellationToken.None).WaitAsync(Deadline));

            Assert.Equal(HttpStatusCode.Unauthorized, client.HttpStatusCode);
            Assert.Equal("denied", client.HttpResponseHeaders["X-Origin-Handshake"].Single());
            Assert.False(client.HttpResponseHeaders.ContainsKey("Content-Length"));
            Assert.Equal("https://origin-response.invalid", client.HttpResponseHeaders["Origin"].Single());
        }

        [Fact]
        public async Task GatewayWebSocket_Origin403RemainsAnOriginResponse()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using LoopbackOrigin origin =
                await LoopbackOrigin.StartAsync(
                    context =>
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                        context.Response.Headers["X-Origin-Handshake"] = "forbidden";
                        context.Response.ContentLength = 7;
                        return context.Response.WriteAsync("denied!", context.RequestAborted);
                    },
                    useTls: true,
                    useWebSockets: true,
                    certificate: certificate).WaitAsync(Deadline);
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            await using var harness =
                await RegressionProxyHarness.StartAsync(
                    CreateUpstreamEgress(gateway, certificatePolicy: authority.Policy))
                    .WaitAsync(Deadline);
            using ClientWebSocket client = harness.CreateWebSocket();

            await Assert.ThrowsAsync<WebSocketException>(
                () =>
                    client.ConnectAsync(new Uri($"wss://127.0.0.1:{origin.Port}/forbidden"), CancellationToken.None)
                        .WaitAsync(Deadline));

            Assert.Equal(HttpStatusCode.Forbidden, client.HttpStatusCode);
            Assert.Equal("forbidden", client.HttpResponseHeaders["X-Origin-Handshake"].Single());
            Assert.False(client.HttpResponseHeaders.ContainsKey("Content-Length"));
        }

        [Fact]
        public async Task GatewayWebSocket_Post101OriginFailureDoesNotLogRequestedSubprotocols()
        {
            const string Canary = "bearer-canary-4f4ef334";
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var origin = new LoopbackHttpServer(
                request =>
                {
                    string accept = WebSocketProxy.CreateSecWebSocketAcceptKey(request.Header("Sec-WebSocket-Key"));
                    return new LoopbackResponse(
                        101,
                        "Switching Protocols",
                        "Upgrade: websocket\r\n" + "Connection: Upgrade\r\n" + $"Sec-WebSocket-Accept: {accept}\r\n" +
                        "Sec-WebSocket-Protocol: not-requested\r\n",
                        NoLength: true);
                },
                new LoopbackTls(certificate));
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port));
            await using var harness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway, certificatePolicy: authority.Policy)).WaitAsync(Deadline);
            using var client = harness.CreateWebSocket();
            client.Options.AddSubProtocol(Canary);

            await Assert.ThrowsAnyAsync<Exception>(
                () => client.ConnectAsync(
                    new Uri($"wss://127.0.0.1:{origin.Port}/socket"),
                    CancellationToken.None).WaitAsync(Deadline));

            Assert.Equal(Canary, Assert.Single(origin.Requests).Header("Sec-WebSocket-Protocol"));
            Assert.DoesNotContain(harness.Logs, entry => entry.Message.Contains(Canary, StringComparison.Ordinal));
            Assert.Contains(
                harness.Logs,
                entry => entry.Message.Contains(
                    "The origin WebSocket handshake failed (origin.websocket).",
                    StringComparison.Ordinal));
        }

        [Fact]
        public async Task GatewayWebSocket_ProxyConnect403MapsToRefused()
        {
            await using var gateway =
                new LoopbackGateway(_ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.Forbidden, "refused")));
            await using var harness =
                await RegressionProxyHarness.StartAsync(CreateUpstreamEgress(gateway)).WaitAsync(Deadline);
            using ClientWebSocket client = harness.CreateWebSocket();

            await Assert.ThrowsAsync<WebSocketException>(
                () =>
                    client.ConnectAsync(new Uri("wss://refused.invalid:443/socket"), CancellationToken.None)
                        .WaitAsync(Deadline));

            Assert.Equal(HttpStatusCode.BadGateway, client.HttpStatusCode);
            Assert.Contains(
                harness.Logs,
                entry =>
                    entry.Message.Contains(
                        "The request failed on the configured gateway route " + "(gateway.refused).",
                        StringComparison.Ordinal));
            await gateway.WaitForRequestAsync().WaitAsync(Deadline);
        }

        [Fact]
        public async Task GatewayWebSocket_CallerCancellationStaysCancellation()
        {
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Stall());
            await using var egress = CreateUpstreamEgress(gateway);
            using var cancellation = new CancellationTokenSource();
            Task<ClientWebSocket> opening =
                egress.OpenWebSocketAsync(
                    new Uri("wss://cancel.invalid:443/socket"),
                    Array.Empty<KeyValuePair<string, string>>(),
                    Array.Empty<string>(),
                    cancellation.Token);
            await gateway.WaitForRequestAsync().WaitAsync(Deadline);
            await cancellation.CancelAsync();

            Exception failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);

            Assert.False(GatewayFailureDiagnostic.TryGet(failure, out _));
        }

        [Fact]
        public async Task GatewayWebSocket_HandshakeDeadlineMapsTo504()
        {
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Stall());
            await using var harness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway, connectTimeoutSeconds: 1)).WaitAsync(Deadline);
            using var client = harness.CreateWebSocket();

            await Assert.ThrowsAsync<WebSocketException>(
                () => client.ConnectAsync(
                    new Uri("wss://deadline.invalid:443/socket"),
                    CancellationToken.None).WaitAsync(Deadline));

            Assert.Equal(HttpStatusCode.GatewayTimeout, client.HttpStatusCode);
            await gateway.WaitForRequestAsync().WaitAsync(Deadline);
        }

        [Fact]
        public async Task GatewayConnectResponsePreservesFragmentedTerminatorOverread()
        {
            using var stream = new FragmentedReadStream(
            [
                "HTTP/1.1 200 OK\r\nX-Test: value\r"u8.ToArray(),
                "\n\r"u8.ToArray(),
                "\noverread"u8.ToArray(),
            ]);

            ReadOnlyMemory<byte> overread =
                await UpstreamCaptureEgress.ReadConnectResponseAsync(stream, CancellationToken.None)
                    .WaitAsync(Deadline);

            Assert.Equal("overread"u8.ToArray(), overread.ToArray());
        }

        [Fact]
        public async Task GatewayConnectResponseResetsScanAfterInterimCompaction()
        {
            using var stream = new FragmentedReadStream(
            [
                "HTTP/1.1 100 Continue\r\n\r"u8.ToArray(),
                "\nHTTP/1.1 200 OK\r\n\r\nbody"u8.ToArray(),
            ]);

            ReadOnlyMemory<byte> body = await UpstreamCaptureEgress.ReadConnectResponseAsync(
                stream,
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal("body"u8.ToArray(), body.ToArray());
        }

        [Fact]
        public async Task GatewayConnectResponseRejectsMoreThan64KiBWithoutATerminator()
        {
            byte[][] fragments = Enumerable.Range(0, 17).Select(_ => Enumerable.Repeat((byte)'a', 4096).ToArray())
                .ToArray();
            using var stream = new FragmentedReadStream(fragments);

            GatewayEgressException failure = await Assert.ThrowsAsync<GatewayEgressException>(
                () => UpstreamCaptureEgress.ReadConnectResponseAsync(stream, CancellationToken.None));

            Assert.Equal(GatewayEgressFailure.ResponseTooLarge, failure.Failure);
        }

        [Fact]
        public async Task GatewayConnectResponseTotalLimitSurvivesInterimCompaction()
        {
            var fragments = new List<byte[]>();
            for (int index = 0; index < 8; index++)
            {
                fragments.AddRange(Fragment(InterimResponse(8192), 4096));
            }
            fragments.AddRange(Fragment("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), 4096));
            using var stream = new FragmentedReadStream(fragments);

            GatewayEgressException failure = await Assert.ThrowsAsync<GatewayEgressException>(
                () => UpstreamCaptureEgress.ReadConnectResponseAsync(stream, CancellationToken.None));

            Assert.Equal(GatewayEgressFailure.ResponseTooLarge, failure.Failure);
        }

        [Theory]
        [InlineData(8, false)]
        [InlineData(9, true)]
        public async Task GatewayConnectResponseAllowsEightInterimResponsesButRejectsNine(
            int interimResponses,
            bool rejected)
        {
            var fragments = new List<byte[]>();
            for (int index = 0; index < interimResponses; index++)
            {
                fragments.AddRange(Fragment("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), 7));
            }
            fragments.AddRange(Fragment("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), 7));
            using var stream = new FragmentedReadStream(fragments);

            if (rejected)
            {
                GatewayEgressException failure = await Assert.ThrowsAsync<GatewayEgressException>(
                    () => UpstreamCaptureEgress.ReadConnectResponseAsync(stream, CancellationToken.None));
                Assert.Equal(GatewayEgressFailure.InvalidResponse, failure.Failure);
                return;
            }

            ReadOnlyMemory<byte> body = await UpstreamCaptureEgress.ReadConnectResponseAsync(
                stream,
                CancellationToken.None);
            Assert.True(body.IsEmpty);
        }

        [Fact]
        public async Task DirectTlsFailureKeepsDirectUriDiagnostics()
        {
            await using var harness = await RegressionProxyHarness.StartAsync(
                new DirectCaptureEgress(new AuthenticationFailureHandler()))
                .WaitAsync(Deadline);
            using HttpClient client = harness.CreateHttpClient();
            var uri = new Uri("https://direct-tls.invalid/failure");

            using HttpResponseMessage response = await client.GetAsync(uri, CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.DoesNotContain(
                harness.Logs,
                item =>
                    item.Message.Contains("gateway.tls", StringComparison.OrdinalIgnoreCase) ||
                    item.Message.Contains("configured gateway", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(harness.Logs, item => item.Message.Contains(uri.ToString(), StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task WebSocketOriginHeaderIsPreservedAndNeverSynthesized(bool secure, bool upstream)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = secure ? authority.Issue(address: IPAddress.Loopback) : null;
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                async context =>
                {
                    using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                    await release.Task.WaitAsync(Deadline);
                    socket.Abort();
                },
                useTls: secure,
                certificate: certificate,
                useWebSockets: true).WaitAsync(Deadline);
            await using var gateway = upstream ? new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port)) : null;
            await using var harness = await RegressionProxyHarness.StartAsync(
                upstream
                    ? CreateUpstreamEgress(gateway, certificatePolicy: authority.Policy)
                    : new DirectCaptureEgress()).WaitAsync(Deadline);
            var uri = new Uri($"{(secure ? "wss" : "ws")}://127.0.0.1:{origin.Port}/origin-header");
            try
            {
                using (ClientWebSocket supplied = harness.CreateWebSocket())
                {
                    supplied.Options.SetRequestHeader("Origin", "https://client-origin.example");
                    await supplied.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
                }
                using (ClientWebSocket absent = harness.CreateWebSocket())
                {
                    await absent.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
                }

                ObservedRequest[] requests = origin.Requests.ToArray();
                Assert.Equal(2, requests.Length);
                Assert.True(requests[0].Headers.TryGetValue("Origin", out string forwardedOrigin));
                Assert.Equal("https://client-origin.example", forwardedOrigin);
                Assert.False(requests[1].Headers.ContainsKey("Origin"));
            }
            finally
            {
                release.TrySetResult();
            }
        }

        [Fact]
        public async Task DirectRequestWithGatewayMarkerForwardsNormally()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var harness = await RegressionProxyHarness.StartAsync(
                new DirectCaptureEgress()).WaitAsync(Deadline);
            using HttpClient client = harness.CreateHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, origin.Url("/direct-marker"));
            request.Headers.TryAddWithoutValidation("Via", "1.1 xmat-capture-gateway");

            using HttpResponseMessage response =
                await client.SendAsync(request, CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(origin.Requests);
        }

        [Fact]
        public async Task AutoResponderMockWithGatewayMarkerStaysLocal()
        {
            await using var gateway = new LoopbackGateway(
                _ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.OK, "wrong")));
            var rules = new AutoResponderRules();
            const string Url = "http://mock.invalid/local";
            rules.Add(new AutoResponderRule(Url, "GET", 203, string.Empty, "local", 0));
            UpstreamCaptureEgress egress = CreateUpstreamEgress(gateway);
            string marker = await ObserveGatewayMarkerAsync(egress, gateway);
            int gatewayRequests = gateway.Requests.Count;
            await using var harness = await RegressionProxyHarness.StartAsync(
                egress,
                proxy => proxy.AutoResponder = rules).WaitAsync(Deadline);
            using HttpClient client = harness.CreateHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            request.Headers.TryAddWithoutValidation("Via", marker);

            using HttpResponseMessage response =
                await client.SendAsync(request, CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal((HttpStatusCode)203, response.StatusCode);
            Assert.Equal("local", await response.Content.ReadAsStringAsync().WaitAsync(Deadline));
            Assert.Equal(gatewayRequests, gateway.Requests.Count);

            harness.Proxy.WebRequestPolicyAsync = (args, _) =>
            {
                args.Request.Headers.Remove("Via");
                return Task.FromResult(true);
            };
            using var scripted = new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/script-loop");
            scripted.Headers.TryAddWithoutValidation("Via", marker);
            using HttpResponseMessage refused = await client.SendAsync(
                scripted,
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(HttpStatusCode.LoopDetected, refused.StatusCode);
            Assert.Equal(gatewayRequests, gateway.Requests.Count);
        }

        [Fact]
        public async Task UpstreamLoopMarkerIsRunSpecificAndChangesAfterRestart()
        {
            await using var gateway = new LoopbackGateway(
                _ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.OK, "ok")));
            var target = new Uri("http://marker.invalid/test");
            string firstMarker;
            await using (var first =
                await RegressionProxyHarness.StartAsync(CreateUpstreamEgress(gateway)).WaitAsync(Deadline))
            {
                using HttpClient client = first.CreateHttpClient();
                using (HttpResponseMessage response =
                    await client.GetAsync(target, CancellationToken.None).WaitAsync(Deadline))
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                }
                firstMarker = (await gateway.WaitForRequestAsync().WaitAsync(Deadline)).Header("Via");
                using (HttpResponseMessage response =
                    await client.GetAsync(target, CancellationToken.None).WaitAsync(Deadline))
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                }
                string stableMarker = (await gateway.WaitForRequestAsync().WaitAsync(Deadline)).Header("Via");
                Assert.Equal(firstMarker, stableMarker);
                Assert.Matches("^1\\.1 xmat-[0-9a-f]{32}$", firstMarker);
                int before = gateway.Requests.Count;
                using var own = new HttpRequestMessage(HttpMethod.Get, target);
                own.Headers.TryAddWithoutValidation("Via", firstMarker);
                using HttpResponseMessage loop =
                    await client.SendAsync(own, CancellationToken.None).WaitAsync(Deadline);
                Assert.Equal(HttpStatusCode.LoopDetected, loop.StatusCode);
                Assert.Equal(before, gateway.Requests.Count);
            }

            await using var restarted =
                await RegressionProxyHarness.StartAsync(CreateUpstreamEgress(gateway)).WaitAsync(Deadline);
            using HttpClient restartedClient = restarted.CreateHttpClient();
            using (HttpResponseMessage response =
                await restartedClient.GetAsync(target, CancellationToken.None).WaitAsync(Deadline))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            string restartedMarker = (await gateway.WaitForRequestAsync().WaitAsync(Deadline)).Header("Via");
            using var fromOtherRun = new HttpRequestMessage(HttpMethod.Get, target);
            fromOtherRun.Headers.TryAddWithoutValidation("Via", firstMarker);
            using HttpResponseMessage accepted =
                await restartedClient.SendAsync(fromOtherRun, CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            await gateway.WaitForRequestAsync().WaitAsync(Deadline);
            using var legacy = new HttpRequestMessage(HttpMethod.Get, target);
            legacy.Headers.TryAddWithoutValidation("Via", "1.1 xmat-capture-gateway");
            using HttpResponseMessage legacyAccepted =
                await restartedClient.SendAsync(legacy, CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(HttpStatusCode.OK, legacyAccepted.StatusCode);
            await gateway.WaitForRequestAsync().WaitAsync(Deadline);
            Assert.NotEqual(firstMarker, restartedMarker);
        }

        private static byte[] InterimResponse(int size)
        {
            const string Prefix = "HTTP/1.1 100 Continue\r\nX-Pad: ";
            const string Suffix = "\r\n\r\n";
            int padding = size - Encoding.ASCII.GetByteCount(Prefix) - Encoding.ASCII.GetByteCount(Suffix);
            Assert.True(padding >= 0);
            byte[] response = Encoding.ASCII.GetBytes(Prefix + new string('a', padding) + Suffix);
            Assert.Equal(size, response.Length);
            return response;
        }

        private static IEnumerable<byte[]> Fragment(byte[] value, int maximum)
        {
            Assert.InRange(maximum, 1, 4096);
            for (int offset = 0; offset < value.Length; offset += maximum)
            {
                yield return value.AsSpan(offset, Math.Min(maximum, value.Length - offset)).ToArray();
            }
        }

        private static async Task<string> SendRawHttpRequestAsync(RegressionProxyHarness harness, string request)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(request),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            using var received = new MemoryStream();
            await stream.CopyToAsync(received, CancellationToken.None).WaitAsync(Deadline);
            return Encoding.ASCII.GetString(received.ToArray());
        }

        private static async Task EchoOneWebSocketAsync(Microsoft.AspNetCore.Http.HttpContext context)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(Deadline);
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            byte[] message = await ReceiveMessageAsync(socket, timeout.Token);
            await socket.SendAsync(message, WebSocketMessageType.Text, true, timeout.Token);
            WebSocketReceiveResult close = await socket.ReceiveAsync(new byte[1], timeout.Token);
            if (close.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(
                    close.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                    close.CloseStatusDescription,
                    timeout.Token);
            }
        }

        private static async Task<string> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken) =>
            Encoding.UTF8.GetString(await ReceiveMessageAsync(socket, cancellationToken));

        private static async Task<byte[]> ReceiveMessageAsync(WebSocket socket, CancellationToken cancellationToken)
        {
            using var payload = new MemoryStream();
            var buffer = new byte[1024];
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return Array.Empty<byte>();
                }
                payload.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                {
                    return payload.ToArray();
                }
            }
        }

        private static UpstreamCaptureEgress CreateUpstreamEgress(
            LoopbackGateway gateway,
            int connectTimeoutSeconds = 15,
            Func<X509ChainPolicy> certificatePolicy = null)
        {
            Assert.True(
                UpstreamGatewayConfiguration.TryCreate(
                    gateway.Url,
                    GatewayAuthenticationKind.None,
                    null,
                    connectTimeoutSeconds,
                    out UpstreamGatewayConfiguration configuration,
                    out GatewayConfigurationFailure failure),
                failure.ToString());
            return new UpstreamCaptureEgress(
                configuration,
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                certificatePolicy);
        }

        private static async Task<string> ObserveGatewayMarkerAsync(
            UpstreamCaptureEgress egress,
            LoopbackGateway gateway)
        {
            using HttpResponseMessage response = await egress.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://marker.invalid/seed"),
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None).WaitAsync(Deadline);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            GatewayRequest request = await gateway.WaitForRequestAsync().WaitAsync(Deadline);
            string marker = request.Header("Via");
            Assert.Matches("^1\\.1 xmat-[0-9a-f]{32}$", marker);
            return marker;
        }

        private static int UnusedPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static byte[] HttpResponse(HttpStatusCode status, string body)
        {
            byte[] content = Encoding.UTF8.GetBytes(body);
            return Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {(int)status} {status}\r\n" + $"Content-Length: {content.Length}\r\n" +
                    "Connection: close\r\n\r\n")
                .Concat(content)
                .ToArray();
        }

        private sealed class RegressionProxyHarness : IAsyncDisposable
        {
            private readonly ProxyTestHarness _inner;
            private int _stopped;

            private RegressionProxyHarness(ProxyTestHarness inner, ConcurrentQueue<LogEntry> logs)
            {
                _inner = inner;
                Logs = logs;
            }

            internal WebServiceProxy Proxy => _inner.Proxy;
            internal ForwardProxyConnectionHandler ConnectionHandler => _inner.ConnectionHandler;
            internal int Port => _inner.Port;
            internal ConcurrentQueue<LogEntry> Logs { get; }
            internal ConcurrentQueue<ClientRequest> CapturedRequests => _inner.CapturedRequests;

            internal static async Task<RegressionProxyHarness>
                StartAsync(
                    ICaptureEgress egress,
                    Action<WebServiceProxy> configure = null,
                    ProxyRequestReadPolicy requestPolicy = null,
                    ProxyRequestBufferBudget requestBufferBudget = null)
            {
                ArgumentNullException.ThrowIfNull(egress);
                var logs = new ConcurrentQueue<LogEntry>();
                var proxy = new WebServiceProxy();
                ProxyTestHarness inner =
                    await ProxyTestHarness.StartAsync(
                        proxy: proxy,
                        logObserver: (connectionId, level, message) => logs.Enqueue(new(connectionId, level, message)),
                        egress: egress,
                        requestPolicy: requestPolicy,
                        requestBufferBudget: requestBufferBudget).WaitAsync(Deadline);
                configure?.Invoke(proxy);
                inner.ConnectionHandler.LogObserver = (level, message) => logs.Enqueue(new(0, level, message));
                return new(inner, logs);
            }

            internal HttpClient CreateHttpClient() => new(new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{Port}"),
                UseProxy = true,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            });

            internal ClientWebSocket CreateWebSocket()
            {
                var socket = new ClientWebSocket();
                socket.Options.Proxy = new WebProxy($"http://127.0.0.1:{Port}");
                socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                socket.Options.CollectHttpResponseDetails = true;
                return socket;
            }

            internal async Task StopAsync()
            {
                if (Interlocked.Exchange(ref _stopped, 1) != 0)
                {
                    return;
                }
                await _inner.DisposeAsync().AsTask().WaitAsync(Deadline);
            }

            public async ValueTask DisposeAsync() => await StopAsync();
        }

        private sealed record LogEntry(int ConnectionId, LogLevel Level, string Message);

        private sealed class FragmentedReadStream : Stream
        {
            private readonly Queue<byte[]> _fragments;

            internal FragmentedReadStream(IEnumerable<byte[]> fragments)
            {
                _fragments = new Queue<byte[]>(fragments);
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_fragments.TryDequeue(out byte[] fragment))
                {
                    return ValueTask.FromResult(0);
                }
                Assert.True(fragment.Length <= buffer.Length);
                fragment.AsSpan().CopyTo(buffer.Span);
                return ValueTask.FromResult(fragment.Length);
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        private sealed record GatewayRequest(string Method, string Target, IReadOnlyDictionary<string, string> Headers)
        {
            internal string Header(string name) => Headers.TryGetValue(name, out string value) ? value : null;
        }

        private abstract record GatewayPlan
        {
            internal sealed record Forward(int Port, byte[] ConnectOverread = null) : GatewayPlan;

            internal sealed record Respond(byte[] Bytes) : GatewayPlan;

            internal sealed record Stall : GatewayPlan;
        }

        private sealed class TlsHandshakeStallGateway : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task _serving;
            private int _connections;

            internal TlsHandshakeStallGateway()
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _serving = Task.Run(ServeAsync);
            }

            internal int Port { get; }
            internal string Url => $"https://127.0.0.1:{Port}";
            internal Task Accepted => _accepted.Task;
            internal int Connections => Volatile.Read(ref _connections);

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                try
                {
                    await _serving.WaitAsync(Deadline);
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                }
                _stop.Dispose();
            }

            private async Task ServeAsync()
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                _accepted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
            }
        }

        private sealed class LoopbackGateway : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly ConcurrentBag<Task> _connections = new();
            private readonly ConcurrentQueue<GatewayRequest> _requests = new();
            private readonly ConcurrentQueue<IPEndPoint> _originConnections = new();
            private readonly SemaphoreSlim _arrivals = new(0);
            private readonly SemaphoreSlim _closures = new(0);
            private readonly TaskCompletionSource _releaseStalls =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Func<GatewayRequest, GatewayPlan> _plan;
            private readonly Task _accepting;

            internal LoopbackGateway(Func<GatewayRequest, GatewayPlan> plan)
            {
                _plan = plan ?? throw new ArgumentNullException(nameof(plan));
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _accepting = Task.Run(AcceptAsync);
            }

            internal int Port { get; }
            internal string Url => $"http://127.0.0.1:{Port}";
            internal IReadOnlyCollection<GatewayRequest> Requests => _requests.ToArray();
            internal IReadOnlyCollection<IPEndPoint> OriginConnections => _originConnections.ToArray();

            internal async Task<GatewayRequest> WaitForRequestAsync()
            {
                await _arrivals.WaitAsync(CancellationToken.None).WaitAsync(Deadline);
                return _requests.Last();
            }

            internal Task WaitForConnectionClosedAsync() => _closures.WaitAsync(CancellationToken.None);

            public async ValueTask DisposeAsync()
            {
                _releaseStalls.TrySetResult();
                await _stop.CancelAsync();
                _listener.Stop();
                try
                {
                    await _accepting.WaitAsync(Deadline);
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                }
                await Task.WhenAll(_connections.ToArray()).WaitAsync(Deadline);
                _arrivals.Dispose();
                _closures.Dispose();
                _stop.Dispose();
            }

            private async Task AcceptAsync()
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    }
                    catch (Exception exception) when (
                        exception is OperationCanceledException or ObjectDisposedException or SocketException)
                    {
                        return;
                    }
                    _connections.Add(ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        NetworkStream stream = client.GetStream();
                        RequestHead head = await ReadHeadAsync(stream, _stop.Token);
                        GatewayRequest request = Parse(head.Bytes);
                        _requests.Enqueue(request);
                        _arrivals.Release();
                        switch (_plan(request))
                        {
                            case GatewayPlan.Respond response:
                                await stream.WriteAsync(response.Bytes, _stop.Token);
                                return;
                            case GatewayPlan.Stall:
                                await _releaseStalls.Task.WaitAsync(_stop.Token);
                                return;
                            case GatewayPlan.Forward forward:
                                await ForwardAsync(
                                    stream,
                                    request,
                                    head,
                                    forward.Port,
                                    forward.ConnectOverread,
                                    _stop.Token);
                                return;
                        }
                    }
                    catch (Exception exception) when (
                        !ExceptionUtilities.IsFatal(exception) &&
                        exception is IOException or
                            SocketException or
                            OperationCanceledException or
                            ObjectDisposedException)
                    {
                    }
                    finally
                    {
                        _closures.Release();
                    }
                }
            }

            private async Task ForwardAsync(
                Stream client,
                GatewayRequest request,
                RequestHead head,
                int port,
                byte[] connectOverread,
                CancellationToken cancellationToken)
            {
                using var origin = new TcpClient(AddressFamily.InterNetwork);
                await origin.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
                _originConnections.Enqueue((IPEndPoint)origin.Client.LocalEndPoint);
                NetworkStream server = origin.GetStream();
                if (string.Equals(request.Method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] established =
                        "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray().Concat(
                                connectOverread ?? Array.Empty<byte>())
                            .ToArray();
                    await client.WriteAsync(established, cancellationToken);
                }
                else
                {
                    string text = Encoding.ASCII.GetString(head.Bytes);
                    int lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                    string[] first = text[..lineEnd].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    string target =
                        Uri.TryCreate(first[1], UriKind.Absolute, out Uri absolute) ? absolute.PathAndQuery : first[1];
                    byte[] rewritten = Encoding.ASCII.GetBytes($"{first[0]} {target} {first[2]}" + text[lineEnd..]);
                    await server.WriteAsync(rewritten, cancellationToken);
                }
                if (!head.Overread.IsEmpty)
                {
                    await server.WriteAsync(head.Overread, cancellationToken);
                }

                using var relay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task toServer = client.CopyToAsync(server, relay.Token);
                Task toClient = server.CopyToAsync(client, relay.Token);
                await Task.WhenAny(toServer, toClient);
                await relay.CancelAsync();
                try
                {
                    await Task.WhenAll(toServer, toClient);
                }
                catch (OperationCanceledException) when (relay.IsCancellationRequested)
                {
                }
            }

            private static GatewayRequest Parse(byte[] head)
            {
                string text = Encoding.ASCII.GetString(head);
                string[] lines = text.Split("\r\n", StringSplitOptions.None);
                string[] first = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[line[..colon]] = line[(colon + 1)..].Trim();
                    }
                }
                return new(first[0], first[1], headers);
            }
        }

        private sealed record RequestHead(byte[] Bytes, ReadOnlyMemory<byte> Overread);

        private static async Task<RequestHead> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
        {
            using var bytes = new MemoryStream();
            var buffer = new byte[4096];
            while (bytes.Length <= 64 * 1024)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    throw new IOException("The peer closed before its HTTP head.");
                }
                bytes.Write(buffer, 0, read);
                byte[] current = bytes.GetBuffer();
                int count = checked((int)bytes.Length);
                int end = FindHeaderEnd(current.AsSpan(0, count));
                if (end >= 0)
                {
                    int length = end + 4;
                    return new(current.AsSpan(0, length).ToArray(), current.AsMemory(length, count - length).ToArray());
                }
            }
            throw new IOException("The HTTP head exceeded the test limit.");
        }

        private static int FindHeaderEnd(ReadOnlySpan<byte> bytes)
        {
            for (int index = 0; index <= bytes.Length - 4; index++)
            {
                if (bytes[index] == '\r' && bytes[index + 1] == '\n' && bytes[index + 2] == '\r' &&
                    bytes[index + 3] == '\n')
                {
                    return index;
                }
            }
            return -1;
        }

        private sealed class TcpTestServer : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly Func<TcpClient, CancellationToken, Task> _serve;
            private readonly ConcurrentBag<Task> _connections = new();
            private readonly Task _accepting;

            internal TcpTestServer(Func<TcpClient, CancellationToken, Task> serve)
            {
                _serve = serve ?? throw new ArgumentNullException(nameof(serve));
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _accepting = Task.Run(AcceptAsync);
            }

            internal int Port { get; }

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                try
                {
                    await _accepting.WaitAsync(Deadline);
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                }
                await Task.WhenAll(_connections.ToArray()).WaitAsync(Deadline);
                _stop.Dispose();
            }

            private async Task AcceptAsync()
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    }
                    catch (Exception exception) when (
                        exception is OperationCanceledException or ObjectDisposedException or SocketException)
                    {
                        return;
                    }
                    _connections.Add(ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        await _serve(client, _stop.Token);
                    }
                    catch (Exception exception) when (
                        !ExceptionUtilities.IsFatal(exception) &&
                        exception is IOException or
                            SocketException or
                            OperationCanceledException or
                            ObjectDisposedException)
                    {
                    }
                }
            }
        }

        private sealed class AuthenticationFailureHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken) =>
                Task.FromException<HttpResponseMessage>(
                    new HttpRequestException(
                        HttpRequestError.SecureConnectionError,
                        "Synthetic Direct origin TLS failure.",
                        new AuthenticationException("Synthetic Direct origin TLS failure.")));
        }
    }
}
