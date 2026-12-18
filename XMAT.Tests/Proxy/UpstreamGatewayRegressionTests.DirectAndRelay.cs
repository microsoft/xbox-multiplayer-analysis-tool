// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using XMAT.DataAbstractionLayer;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed partial class UpstreamGatewayRegressionTests
    {
        private static readonly byte[] TunnelOverread = "gateway-overread"u8.ToArray();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PrefixReadStream_DisposedStateIsExplicit(bool disposeAsync)
        {
            var stream = new PrefixReadStream(ReadOnlyMemory<byte>.Empty, new MemoryStream());
            if (disposeAsync)
            {
                await stream.DisposeAsync().AsTask().WaitAsync(Deadline);
            }
            else
            {
                stream.Dispose();
            }

            Exception read = await Record.ExceptionAsync(
                () => stream.ReadAsync(new byte[1], CancellationToken.None).AsTask())
                .WaitAsync(Deadline);
            Exception write = await Record.ExceptionAsync(
                () => stream.WriteAsync(new byte[1], CancellationToken.None).AsTask())
                .WaitAsync(Deadline);
            Exception flush = await Record.ExceptionAsync(() => stream.FlushAsync(CancellationToken.None))
                .WaitAsync(Deadline);
            bool canWrite = false;
            Exception canWriteFailure = Record.Exception(() => canWrite = stream.CanWrite);

            Assert.IsType<ObjectDisposedException>(read);
            Assert.IsType<ObjectDisposedException>(write);
            Assert.IsType<ObjectDisposedException>(flush);
            Assert.False(stream.CanRead);
            Assert.Null(canWriteFailure);
            Assert.False(canWrite);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TunnelRelay_EitherSideClosingObservesBothPumps(bool originCloses)
        {
            ForceFinalization();
            using var unobserved = new UnobservedExceptionScope();

            IReadOnlyCollection<LogEntry> logs =
                originCloses
                    ? await ExerciseTunnelCloseAsync(true).WaitAsync(Deadline)
                    : await ExerciseBackpressuredRelayAsync(stopCapture: false).WaitAsync(Deadline);
            ForceFinalization();

            Assert.Empty(unobserved.Exceptions);
            Assert.DoesNotContain(logs, entry => entry.Level == LogLevel.FATAL);
        }

        [Fact]
        public async Task TunnelRelay_StopWhileBothPumpsAreActiveIsClean()
        {
            ForceFinalization();
            using var unobserved = new UnobservedExceptionScope();

            IReadOnlyCollection<LogEntry> logs =
                await ExerciseBackpressuredRelayAsync(stopCapture: true).WaitAsync(Deadline);
            ForceFinalization();

            Assert.Empty(unobserved.Exceptions);
            Assert.DoesNotContain(logs, entry => entry.Level == LogLevel.FATAL);
        }

        [Fact]
        public async Task DirectBypassConnectSends200BeforeOriginConnection()
        {
            int unavailablePort = UnusedPort();
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress(), ConfigureBypass).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request =
                System.Text.Encoding.ASCII.GetBytes(
                    $"CONNECT 127.0.0.1:{unavailablePort} HTTP/1.1\r\n" + $"Host: 127.0.0.1:{unavailablePort}\r\n\r\n");
            await stream.WriteAsync(request.AsMemory(), CancellationToken.None).AsTask().WaitAsync(Deadline);

            string response = await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 200 ", response, StringComparison.Ordinal);
        }

        [Fact]
        public async Task DirectBypassConnectStillTunnelsAfterScriptChangesResponseStatus()
        {
            await using var origin = new TcpTestServer(async (client, token) =>
            {
                using NetworkStream originStream = client.GetStream();
                byte[] received = new byte[RelayBytes.Length];
                await originStream.ReadExactlyAsync(received, token);
                await originStream.WriteAsync(received, token);
            });
            await using var harness = await RegressionProxyHarness.StartAsync(new DirectCaptureEgress(), proxy =>
            {
                ConfigureBypass(proxy);
                proxy.WebResponsePolicyAsync = (args, _) =>
                {
                    if (args.Request.Method == "CONNECT")
                    {
                        args.Response.Status = "403";
                        args.Response.StatusDescription = "Scripted";
                    }
                    return Task.FromResult(true);
                };
            }).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request = System.Text.Encoding.ASCII.GetBytes(
                $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\n" + $"Host: 127.0.0.1:{origin.Port}\r\n\r\n");

            await stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline);
            await stream.WriteAsync(RelayBytes, CancellationToken.None).AsTask().WaitAsync(Deadline);
            byte[] echoed = new byte[RelayBytes.Length];
            await stream.ReadExactlyAsync(echoed, CancellationToken.None).AsTask().WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 403 ", response, StringComparison.Ordinal);
            Assert.Equal(RelayBytes, echoed);
        }

        [Fact]
        public async Task DirectBypassUsesRawHostWhileUpstreamRejectsIt()
        {
            await using var origin = new TcpTestServer(async (client, token) =>
            {
                using NetworkStream originStream = client.GetStream();
                byte[] received = new byte[RelayBytes.Length];
                await originStream.ReadExactlyAsync(received, token);
                await originStream.WriteAsync(received, token);
            });
            await using var harness = await RegressionProxyHarness.StartAsync(
                new DirectCaptureEgress(),
                ConfigureBypass).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request = System.Text.Encoding.ASCII.GetBytes(
                $"CONNECT 127.1:{origin.Port} HTTP/1.1\r\n" + $"Host: 127.1:{origin.Port}\r\n\r\n");

            await stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline);
            await stream.WriteAsync(RelayBytes, CancellationToken.None).AsTask().WaitAsync(Deadline);
            byte[] echoed = new byte[RelayBytes.Length];
            await stream.ReadExactlyAsync(echoed, CancellationToken.None).AsTask().WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 200 ", response, StringComparison.Ordinal);
            Assert.Equal(RelayBytes, echoed);

            await using var gateway = new LoopbackGateway(
                _ => new GatewayPlan.Respond(HttpResponse(HttpStatusCode.OK, "wrong")));
            await using var upstreamHarness = await RegressionProxyHarness.StartAsync(
                CreateUpstreamEgress(gateway),
                ConfigureBypass).WaitAsync(Deadline);
            using var upstreamClient = new TcpClient();
            await upstreamClient.ConnectAsync(IPAddress.Loopback, upstreamHarness.Port).WaitAsync(Deadline);
            NetworkStream upstreamStream = upstreamClient.GetStream();
            byte[] upstreamRequest = System.Text.Encoding.ASCII.GetBytes(
                "CONNECT 127.1:443 HTTP/1.1\r\n" + "Host: 127.1:443\r\n\r\n");

            await upstreamStream.WriteAsync(upstreamRequest, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string upstreamResponse = await ReadHttpHeadTextAsync(upstreamStream).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 400 ", upstreamResponse, StringComparison.Ordinal);
            Assert.Empty(gateway.Requests);
        }

        [Fact]
        public async Task DirectBypassOriginFailureStillCompletesAndUsesBaselineDiagnostic()
        {
            int unavailablePort = UnusedPort();
            await using var harness = await RegressionProxyHarness.StartAsync(
                new DirectCaptureEgress(),
                ConfigureBypass).WaitAsync(Deadline);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int completionCount = 0;
            harness.Proxy.CompletedSslConnectionRequest += (_, _) =>
            {
                Interlocked.Increment(ref completionCount);
                completed.TrySetResult();
            };
            harness.Proxy.ConnectionClosed += (_, _) => closed.TrySetResult();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request = System.Text.Encoding.ASCII.GetBytes(
                $"CONNECT 127.0.0.1:{unavailablePort} HTTP/1.1\r\n" + $"Host: 127.0.0.1:{unavailablePort}\r\n\r\n");

            await stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline);
            await completed.Task.WaitAsync(Deadline);
            await closed.Task.WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 200 ", response, StringComparison.Ordinal);
            Assert.Equal(1, completionCount);
            Assert.Contains(
                harness.Logs,
                entry => entry.Level == LogLevel.INFO &&
                    entry.Message == $"Bypassing TLS interception for 127.0.0.1:{unavailablePort}");
            Assert.Contains(
                harness.Logs,
                entry => entry.Level == LogLevel.ERROR &&
                    entry.Message.StartsWith(
                        $"Failed to connect to 127.0.0.1:{unavailablePort} for bypass tunnel:",
                        StringComparison.Ordinal));
        }

        [Fact]
        public async Task DirectProvenanceWithoutDirectTunnelSupportFailsBeforeConnect200()
        {
            await using var harness = await RegressionProxyHarness.StartAsync(
                new DirectProvenanceOnlyEgress(),
                ConfigureBypass).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();

            await stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes(
                    "CONNECT origin.invalid:443 HTTP/1.1\r\n" + "Host: origin.invalid:443\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 502 ", response, StringComparison.Ordinal);
            Assert.DoesNotContain("HTTP/1.1 200 ", response, StringComparison.Ordinal);
            Assert.Contains(
                harness.Logs,
                entry => entry.Level == LogLevel.ERROR &&
                    entry.Message == "The Direct CONNECT route is unavailable (egress.direct).");
        }

        [Fact]
        public async Task ScriptedWhitespaceBypassHostUsesTheBaselineFailureDiagnostic()
        {
            await using var harness = await RegressionProxyHarness.StartAsync(new DirectCaptureEgress(), proxy =>
            {
                ConfigureBypass(proxy);
                proxy.SslConnectionRequestPolicyAsync = (args, _) =>
                {
                    args.Request.Host = "   ";
                    return Task.FromResult(true);
                };
            }).WaitAsync(Deadline);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Proxy.ConnectionClosed += (_, _) => closed.TrySetResult();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();

            await stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes(
                    "CONNECT origin.invalid:443 HTTP/1.1\r\n" + "Host: origin.invalid:443\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline);
            await closed.Task.WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 200 ", response, StringComparison.Ordinal);
            Assert.Contains(
                harness.Logs,
                entry => entry.Level == LogLevel.ERROR &&
                    entry.Message.StartsWith(
                        "Failed to connect to    :443 for bypass tunnel:",
                        StringComparison.Ordinal));
            Assert.DoesNotContain(
                harness.Logs,
                entry => entry.Message.StartsWith("Exception in connection handler:", StringComparison.Ordinal));
        }

        [Fact]
        public async Task DirectHttp11StripsHopHeadersButKeepsTheCapturedRequest()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request = System.Text.Encoding.ASCII.GetBytes(
                $"GET {origin.Url("/baseline-hop-header")} HTTP/1.1\r\n" + $"Host: 127.0.0.1:{origin.Port}\r\n" +
                "Connection: X-Baseline-Hop, close\r\n" +
                "X-Baseline-Hop: preserved\r\n" +
                "Proxy-Authorization: Basic captured\r\n\r\n");

            await stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadBodiedResponseHeadTextAsync(stream).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 200 ", response, StringComparison.Ordinal);
            ObservedRequest forwarded = Assert.Single(origin.Requests);
            Assert.False(forwarded.Headers.ContainsKey("X-Baseline-Hop"));
            Assert.False(forwarded.Headers.ContainsKey("Proxy-Authorization"));
            ClientRequest captured = Assert.Single(harness.CapturedRequests);
            Assert.Equal("preserved", captured.Headers["X-Baseline-Hop"]);
            Assert.Equal("Basic captured", captured.Headers["Proxy-Authorization"]);
        }

        [Fact]
        public async Task DirectHttp11StripsConnectionNamedContentHeader()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            byte[] request = System.Text.Encoding.ASCII.GetBytes(
                $"GET {origin.Url("/content-hop-header")} HTTP/1.1\r\n" + $"Host: 127.0.0.1:{origin.Port}\r\n" +
                "Connection: Content-Language, close\r\n" +
                "Content-Language: en-US\r\n\r\n");

            await stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadBodiedResponseHeadTextAsync(stream).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 200 ", response, StringComparison.Ordinal);
            ObservedRequest forwarded = Assert.Single(origin.Requests);
            Assert.False(forwarded.Headers.ContainsKey("Content-Language"));
            ClientRequest captured = Assert.Single(harness.CapturedRequests);
            Assert.Equal("en-US", captured.ContentHeaders["Content-Language"]);
        }

        [Fact]
        public void DirectHopStripUsesTheOutboundMessageSnapshot()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://example.test/")
            {
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            request.Headers.TryAddWithoutValidation("Connection", "X-Outbound, Content-Language");
            request.Headers.TryAddWithoutValidation("X-Outbound", "one");
            request.Content.Headers.TryAddWithoutValidation("Content-Language", "en-US");

            ForwardProxyConnectionHandler.StripHopByHopHeaders(request);

            Assert.False(request.Headers.Contains("Connection"));
            Assert.False(request.Headers.Contains("X-Outbound"));
            Assert.False(request.Content.Headers.Contains("Content-Language"));
        }

        [Fact]
        public async Task InterceptedWssStripsConnectionNamedHeader()
        {
            await using LoopbackOrigin origin =
                await LoopbackOrigin.StartAsync(
                    async context =>
                    {
                        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
                        }
                        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                        {
                        }
                    },
                    useTls: true,
                    useWebSockets: true).WaitAsync(Deadline);
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            string authority = $"127.0.0.1:{origin.Port}";

            await stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            string connected = await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline);
            Assert.StartsWith("HTTP/1.1 200 ", connected, StringComparison.Ordinal);
            using var tls = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "127.0.0.1",
                    ApplicationProtocols =
                    [
                        SslApplicationProtocol.Http11,
                    ],
                },
                CancellationToken.None).WaitAsync(Deadline);

            await tls.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes(
                    "GET /socket HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: Upgrade, X-Hop\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Sec-WebSocket-Version: 13\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
                    "X-Hop: 1\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            string upgraded = await ReadHttpHeadTextAsync(tls).WaitAsync(Deadline);

            Assert.StartsWith("HTTP/1.1 101 ", upgraded, StringComparison.Ordinal);
            ObservedRequest forwarded = Assert.Single(origin.Requests);
            Assert.False(forwarded.Headers.ContainsKey("X-Hop"));
            ClientRequest captured = Assert.Single(harness.CapturedRequests);
            Assert.Equal("1", captured.Headers["X-Hop"]);
        }

        [Fact]
        public async Task InterceptedHttpsStripsRawConnectionNamedHeader()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: true).WaitAsync(Deadline);
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            string authority = $"127.0.0.1:{origin.Port}";

            await stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.StartsWith(
                "HTTP/1.1 200 ",
                await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline),
                StringComparison.Ordinal);
            using var tls = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "127.0.0.1",
                    ApplicationProtocols =
                    [
                        SslApplicationProtocol.Http11,
                    ],
                },
                CancellationToken.None).WaitAsync(Deadline);

            await tls.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes(
                    "GET /raw-connection HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                    "Connection: keep-alive, X-Hop\r\n" +
                    "X-Hop: 1\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.StartsWith(
                "HTTP/1.1 200 ",
                await ReadBodiedResponseHeadTextAsync(tls).WaitAsync(Deadline),
                StringComparison.Ordinal);

            ObservedRequest forwarded = Assert.Single(origin.Requests);
            Assert.False(forwarded.Headers.ContainsKey("X-Hop"));
            ClientRequest captured = Assert.Single(harness.CapturedRequests);
            Assert.Equal("1", captured.Headers["X-Hop"]);
        }

        [Fact]
        public async Task InterceptedPlainHttpStripsRawConnectionNamedHeader()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync().WaitAsync(Deadline);
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
            NetworkStream stream = client.GetStream();
            string authority = $"127.0.0.1:{origin.Port}";

            await stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.StartsWith(
                "HTTP/1.1 200 ",
                await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline),
                StringComparison.Ordinal);

            await stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes(
                    "GET /plain-raw-connection HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                    "Connection: keep-alive, X-Hop\r\n" +
                    "X-Hop: 1\r\n\r\n"),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.StartsWith(
                "HTTP/1.1 200 ",
                await ReadBodiedResponseHeadTextAsync(stream).WaitAsync(Deadline),
                StringComparison.Ordinal);

            ObservedRequest forwarded = Assert.Single(origin.Requests);
            Assert.False(forwarded.Headers.ContainsKey("X-Hop"));
            ClientRequest captured = Assert.Single(harness.CapturedRequests);
            Assert.Equal("1", captured.Headers["X-Hop"]);
        }

        [Theory]
        [InlineData("control", 200, 1, 1)]
        [InlineData("http10", 200, 1, 1)]
        [InlineData("lf-head", 200, 1, 1)]
        [InlineData("content-length-over", 413, 0, 0)]
        [InlineData("chunked-over", 413, 0, 0)]
        [InlineData("head-over", 431, 0, 0)]
        [InlineData("fields-over", 431, 0, 0)]
        [InlineData("chunk-size-lf", 400, 0, 0)]
        [InlineData("valid-then-chunk-size-lf", 200, 1, 1)]
        [InlineData("space-before-colon", 400, 0, 0)]
        [InlineData("transfer-and-length", 0, 0, 0)]
        [InlineData("leading-crlf", 200, 1, 1)]
        [InlineData("trailing-crlf", 200, 1, 1)]
        [InlineData("double-space", 200, 1, 1)]
        [InlineData("non-token-header", 200, 1, 1)]
        [InlineData("content-length-plus", 200, 1, 1)]
        [InlineData("content-length-leading-zero", 200, 1, 1)]
        [InlineData("utf8-header", 502, 0, 1)]
        [InlineData("vertical-tab-value", 200, 1, 1)]
        [InlineData("long-chunk-extension", 200, 1, 1)]
        [InlineData("slash-name", 200, 1, 1)]
        [InlineData("at-name", 200, 1, 1)]
        [InlineData("bracket-name", 200, 1, 1)]
        [InlineData("ctl-name", 200, 1, 1)]
        [InlineData("del-name", 200, 1, 1)]
        [InlineData("space-name", 400, 0, 0)]
        [InlineData("nul-name", 400, 0, 0)]
        [InlineData("nonascii-name", 400, 0, 0)]
        [InlineData("cr-lead", 200, 1, 1)]
        [InlineData("crcrlf-lead", 200, 1, 1)]
        public async Task InterceptedHttpsMatchesKestrelCompatibilityAndEgressBoundary(
            string scenario,
            int expectedStatus,
            int expectedOriginRequests,
            int expectedCapturedRequests)
        {
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxBodyBytes = 16,
            };
            await using var harness =
                await RegressionProxyHarness.StartAsync(
                    new DirectCaptureEgress(),
                    requestPolicy: policy).WaitAsync(Deadline);
            InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            string authority = $"127.0.0.1:{origin.Port}";
            byte[] request = CompatibilityRequest(scenario, authority, policy);

            await connection.Stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline);

            if (expectedStatus == 0)
            {
                Assert.Null(response);
            }
            else
            {
                Assert.Matches($"^HTTP/1\\.[01] {expectedStatus} ", response);
            }
            Assert.Equal(expectedOriginRequests, origin.Requests.Count);
            Assert.Equal(expectedCapturedRequests, harness.CapturedRequests.Count);
            if (expectedOriginRequests != 0)
            {
                ObservedRequest forwarded = Assert.Single(origin.Requests);
                Assert.False(forwarded.Headers.ContainsKey("X-Hop"));
            }
            if (scenario is
                "space-before-colon" or
                "chunk-size-lf" or
                "transfer-and-length" or
                "slash-name" or
                "at-name" or
                "bracket-name" or
                "ctl-name" or
                "del-name" or
                "space-name" or
                "nul-name" or
                "nonascii-name" or
                "cr-lead" or
                "crcrlf-lead")
            {
                int expectedErrors = scenario == "transfer-and-length" ? 1 : 0;
                Assert.Equal(expectedErrors, harness.Logs.Count(entry => entry.Level == LogLevel.ERROR));
                if (expectedErrors != 0)
                {
                    Assert.Contains(
                        harness.Logs,
                        entry =>
                            entry.ConnectionId == 1000 && entry.Level == LogLevel.ERROR &&
                            entry.Message.Contains("interception.http1", StringComparison.Ordinal));
                }
            }
        }

        [Theory]
        [InlineData(AutoResponderAction.Drop)]
        [InlineData(AutoResponderAction.Reset)]
        public async Task InterceptedAutoResponderFailureActionsLogNoTeardownErrors(AutoResponderAction action)
        {
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            harness.Proxy.AutoResponder.Add(
                new AutoResponderRule(
                    origin.Url("/terminal"),
                    "GET",
                    0,
                    string.Empty,
                    string.Empty,
                    0,
                    action: action));
            InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            string response = null;
            try
            {
                string authority = $"127.0.0.1:{origin.Port}";
                await connection.Stream.WriteAsync(
                    System.Text.Encoding.ASCII.GetBytes("GET /terminal HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n"),
                    CancellationToken.None).AsTask().WaitAsync(Deadline);
                try
                {
                    response = await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline);
                }
                catch (Exception exception) when (
                    exception is IOException or SocketException or ObjectDisposedException)
                {
                }
            }
            finally
            {
                connection.Dispose();
            }
            await harness.StopAsync();

            Assert.Null(response);
            Assert.Empty(origin.Requests);
            Assert.Equal("/terminal", Assert.Single(harness.CapturedRequests).Path);
            Assert.DoesNotContain(harness.Logs, entry => entry.Level == LogLevel.ERROR);
        }

        [Fact]
        public async Task UpgradeWithBodyKeepsThePipelinedRequestAligned()
        {
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            string authority = $"127.0.0.1:{origin.Port}";
            byte[] requests =
                System.Text.Encoding.ASCII.GetBytes(
                    "POST /upgrade-body HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: Upgrade\r\n" +
                    "Upgrade: h2c\r\n" +
                    "Content-Length: 5\r\n\r\n" +
                    "hello" +
                    "GET /after-upgrade HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n" +
                    "Connection: close\r\n\r\n");

            await connection.Stream.WriteAsync(requests, CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.Matches(
                "^HTTP/1\\.[01] 200 ",
                await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));
            Assert.Matches(
                "^HTTP/1\\.[01] 200 ",
                await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));

            Assert.Equal(
                new[]
                {
                    "/upgrade-body",
                    "/after-upgrade",
                },
                origin.Requests.Select(request => request.Path));
            Assert.Equal(2, harness.CapturedRequests.Count);
        }

        [Fact]
        public async Task DeclinedUpgradePendingOverflowPreservesCandidateAndRefusesFollowingRequests()
        {
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            string authority = $"127.0.0.1:{origin.Port}";
            var requests = new System.Text.StringBuilder(64 * 1024);
            requests.Append(
                "GET /up HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: Upgrade\r\n" + "Upgrade: h2c\r\n\r\n");
            for (var index = 0; index < 1101; index++)
            {
                requests.Append("GET /later-");
                requests.Append(index);
                requests.Append(" HTTP/1.1\r\nHost: ");
                requests.Append(authority);
                requests.Append("\r\n\r\n");
            }

            await connection.Stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes(requests.ToString()),
                CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.Matches(
                "^HTTP/1\\.[01] 200 ",
                await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));
            Assert.Null(await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline));

            Assert.Equal("/up", Assert.Single(origin.Requests).Path);
            Assert.Equal("/up", Assert.Single(harness.CapturedRequests).Path);
            Assert.Equal(
                1,
                harness.Logs.Count(
                    entry =>
                        entry.ConnectionId == 1000 && entry.Level == LogLevel.ERROR &&
                        entry.Message.Contains("interception.http1", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task LfOnlyChunkTrailerKeepsTheNextRequestAligned()
        {
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            string authority = $"127.0.0.1:{origin.Port}";
            byte[] requests =
                System.Text.Encoding.ASCII.GetBytes(
                    "POST /trailers HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Transfer-Encoding: chunked\r\n" +
                    "Trailer: X-Checksum\r\n\r\n" +
                    "4\r\ntest\r\n" +
                    "0\r\nX-Checksum: yes\n\n" +
                    "GET /after-trailers HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n" +
                    "Connection: close\r\n\r\n");

            await connection.Stream.WriteAsync(requests, CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.Matches(
                "^HTTP/1\\.[01] 200 ",
                await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));
            Assert.Matches(
                "^HTTP/1\\.[01] 200 ",
                await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));

            Assert.Equal(
                new[]
                {
                    "/trailers",
                    "/after-trailers",
                },
                origin.Requests.Select(request => request.Path));
        }

        [Fact]
        public async Task Http10KeepAliveThenHttp11KeepsBaselineAlignment()
        {
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            string authority = $"127.0.0.1:{origin.Port}";
            byte[] requests =
                System.Text.Encoding.ASCII.GetBytes(
                    "GET /k1 HTTP/1.0\r\n" + $"Host: {authority}\r\n" + "Connection: keep-alive\r\n\r\n" +
                    "GET /k2 HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n" +
                    "Connection: close\r\n\r\n");

            await connection.Stream.WriteAsync(requests, CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.Matches(
                "^HTTP/1\\.[01] 200 ",
                await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));
            Assert.Matches(
                "^HTTP/1\\.[01] 200 ",
                await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));
            Assert.Null(await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline));

            Assert.Equal(new[] { "/k1", "/k2" }, origin.Requests.Select(request => request.Path));
        }

        private const int KestrelFinalCrlfAllowance = 2;

        [Theory]
        [InlineData(KestrelFinalCrlfAllowance, 200)]
        [InlineData(KestrelFinalCrlfAllowance + 1, 431)]
        public async Task InterceptedHeaderLimitMatchesKestrelBoundary(int extraBytes, int expectedStatus)
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            await using LoopbackOrigin origin =
                await FixedLengthOriginAsync(
                    maxRequestHeadersTotalSize: 2 * policy.MaxHeaderBytes,
                    maxRequestLineSize: 2 * 8 * 1024);
            await using var harness =
                await RegressionProxyHarness.StartAsync(
                    new DirectCaptureEgress(),
                    requestPolicy: policy).WaitAsync(Deadline);
            using InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            string authority = $"127.0.0.1:{origin.Port}";
            const int MaxRequestLineBytes = 8 * 1024;
            const string RequestLinePrefix = "GET ";
            const string RequestLineSuffix = " HTTP/1.1\r\n";
            string target =
                "/" + new string('p', MaxRequestLineBytes - RequestLinePrefix.Length - RequestLineSuffix.Length - 1);
            string requestLine = RequestLinePrefix + target + RequestLineSuffix;
            Assert.Equal(MaxRequestLineBytes, System.Text.Encoding.ASCII.GetByteCount(requestLine));
            string prefix = requestLine + $"Host: {authority}\r\n" + "X-Pad: ";
            const string suffix = "\r\nConnection: close\r\n\r\n";
            int padding =
                policy.MaxHeaderBytes -
                System.Text.Encoding.ASCII.GetByteCount($"Host: {authority}\r\n" + "X-Pad: " + suffix) +
                extraBytes;
            Assert.True(padding >= 0);
            byte[] request = System.Text.Encoding.ASCII.GetBytes(prefix + new string('a', padding) + suffix);

            await connection.Stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
            string response = await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline);

            Assert.Matches($"^HTTP/1\\.[01] {expectedStatus} ", response);
            int expectedExchanges = expectedStatus == 200 ? 1 : 0;
            Assert.Equal(expectedExchanges, origin.Requests.Count);
            Assert.Equal(expectedExchanges, harness.CapturedRequests.Count);
        }

        [Fact]
        public async Task ObserverBudgetExhaustionReturns503WithoutCaptureAndReleasesSharedBudget()
        {
            ProxyRequestBufferBudget budget = ProxyRequestBufferBudget.Shared;
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(
                    new DirectCaptureEgress(),
                    requestBufferBudget: budget).WaitAsync(Deadline);
            using InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            long starting = budget.ReservedBytes;
            Assert.True(budget.TryReserve(budget.MaximumBytes - starting - 1024, out ProxyRequestBufferLease held));
            long heldOnly = budget.ReservedBytes;
            try
            {
                try
                {
                    string authority = $"127.0.0.1:{origin.Port}";
                    byte[] request =
                        System.Text.Encoding.ASCII.GetBytes(
                            "GET /observer-budget HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X-Pad: " +
                            new string('a', 1500) +
                            "\r\n\r\n");

                    await connection.Stream.WriteAsync(request, CancellationToken.None).AsTask().WaitAsync(Deadline);
                    string response = await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline);

                    Assert.Matches("^HTTP/1\\.[01] 503 ", response);
                    Assert.Contains("\r\nConnection: close\r\n", response, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("\r\nContent-Length: 0\r\n", response, StringComparison.OrdinalIgnoreCase);
                    Assert.Null(await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline));
                    Assert.Empty(origin.Requests);
                    Assert.Empty(harness.CapturedRequests);
                    Assert.Equal(
                        1,
                        harness.Logs.Count(
                            entry =>
                                entry.Level == LogLevel.WARN && entry.ConnectionId == 1000 &&
                                entry.Message.Contains("interception.http1.budget", StringComparison.Ordinal)));
                    Assert.DoesNotContain(harness.Logs, entry => entry.Level == LogLevel.ERROR);
                }
                finally
                {
                    connection.Dispose();
                }
                await WaitForReservedBytesAsync(budget, heldOnly);
            }
            finally
            {
                held.Dispose();
            }
            await WaitForReservedBytesAsync(budget, starting);
        }

        [Fact]
        public async Task ChunkedObserverBudgetFailureUsesTunnelDiagnosticId()
        {
            ProxyRequestBufferBudget budget = ProxyRequestBufferBudget.Shared;
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(
                    new DirectCaptureEgress(),
                    requestBufferBudget: budget).WaitAsync(Deadline);
            InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            long starting = budget.ReservedBytes;
            Assert.True(budget.TryReserve(budget.MaximumBytes - starting - 768, out ProxyRequestBufferLease held));
            long heldOnly = budget.ReservedBytes;
            try
            {
                try
                {
                    string authority = $"127.0.0.1:{origin.Port}";
                    await connection.Stream.WriteAsync(
                        System.Text.Encoding.ASCII.GetBytes(
                            "POST /chunk-budget HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                            "Transfer-Encoding: chunked\r\n\r\n" +
                            "1\r\na\r\n0\r\n\r\n"),
                        CancellationToken.None).AsTask().WaitAsync(Deadline);
                    string response = await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline);

                    Assert.Matches("^HTTP/1\\.[01] 503 ", response);
                    Assert.Empty(origin.Requests);
                    Assert.Empty(harness.CapturedRequests);
                    Assert.Equal(
                        1,
                        harness.Logs.Count(
                            entry =>
                                entry.ConnectionId == 1000 && entry.Level == LogLevel.WARN &&
                                entry.Message.Contains("interception.http1.budget", StringComparison.Ordinal)));
                }
                finally
                {
                    connection.Dispose();
                }
                await WaitForReservedBytesAsync(budget, heldOnly);
            }
            finally
            {
                held.Dispose();
            }
            await WaitForReservedBytesAsync(budget, starting);
        }

        [Fact]
        public async Task PipelinedObserverBudgetExhaustionPreservesEarlierRequest()
        {
            ProxyRequestBufferBudget budget = ProxyRequestBufferBudget.Shared;
            await using LoopbackOrigin origin = await FixedLengthOriginAsync();
            await using var harness =
                await RegressionProxyHarness.StartAsync(
                    new DirectCaptureEgress(),
                    requestBufferBudget: budget).WaitAsync(Deadline);
            InterceptedTlsConnection connection = await OpenInterceptedTlsAsync(harness, origin.Port);
            long starting = budget.ReservedBytes;
            Assert.True(
                budget.TryReserve(budget.MaximumBytes - starting - (20 * 1024), out ProxyRequestBufferLease held));
            long heldOnly = budget.ReservedBytes;
            try
            {
                try
                {
                    string authority = $"127.0.0.1:{origin.Port}";
                    byte[] pipelined =
                        System.Text.Encoding.ASCII.GetBytes(
                            "GET /budget-first HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n" +
                            "GET /budget-second HTTP/1.1\r\n" +
                            $"Host: {authority}\r\n");
                    byte[] exhaustingTail =
                        System.Text.Encoding.ASCII.GetBytes(
                            "X-Pad: " + new string('a', 24 * 1024) + "\r\nConnection: close\r\n\r\n");

                    await connection.Stream.WriteAsync(pipelined, CancellationToken.None).AsTask().WaitAsync(Deadline);
                    Assert.Matches(
                        "^HTTP/1\\.[01] 200 ",
                        await ReadFixedLengthResponseAsync(connection.Stream).WaitAsync(Deadline));
                    await connection.Stream.WriteAsync(
                        exhaustingTail,
                        CancellationToken.None).AsTask().WaitAsync(Deadline);
                    string rejected = await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline);
                    Assert.Matches("^HTTP/1\\.[01] 503 ", rejected);
                    Assert.Contains("\r\nConnection: close\r\n", rejected, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("\r\nContent-Length: 0\r\n", rejected, StringComparison.OrdinalIgnoreCase);
                    Assert.Null(await ReadResponseHeadOrEofAsync(connection.Stream).WaitAsync(Deadline));
                    Assert.Equal("/budget-first", Assert.Single(origin.Requests).Path);
                    Assert.Equal("/budget-first", Assert.Single(harness.CapturedRequests).Path);
                    Assert.Equal(
                        1,
                        harness.Logs.Count(
                            entry =>
                                entry.Level == LogLevel.WARN && entry.ConnectionId == 1000 &&
                                entry.Message.Contains("interception.http1.budget", StringComparison.Ordinal)));
                    Assert.DoesNotContain(harness.Logs, entry => entry.Level == LogLevel.ERROR);
                }
                finally
                {
                    connection.Dispose();
                }
                await WaitForReservedBytesAsync(budget, heldOnly);
            }
            finally
            {
                held.Dispose();
            }
            await WaitForReservedBytesAsync(budget, starting);
        }

        [Fact]
        public async Task Http11UpstreamWebSocketFailureUsesOriginDiagnostic()
        {
            const string Canary = "requested-subprotocol-canary";
            await using var egress =
                new FailingUpstreamWebSocketEgress(new WebSocketException("Synthetic upstream failure " + Canary));
            using var log = new MemoryStream();
            using var logger = new Logger();
            logger.InitLog(log, LogLevel.DEBUG);
            var proxy = new WebSocketProxy(egress);
            using var client = new MemoryStream();
            var request = new ClientRequest
            {
                Method = "GET",
                Version = "HTTP/1.1",
            };
            request.Headers["Upgrade"] = "websocket";
            request.Headers["Connection"] = "Upgrade";
            request.Headers["Sec-WebSocket-Version"] = "13";
            request.Headers["Sec-WebSocket-Key"] = "dGhlIHNhbXBsZSBub25jZQ==";

            await proxy.StartWebSocketProxy(
                42,
                new Uri("http://example.test/socket"),
                client,
                request,
                logger,
                null,
                CancellationToken.None);
            logger.CloseLog();
            string logged = System.Text.Encoding.UTF8.GetString(log.ToArray());

            Assert.Contains(
                "The origin WebSocket handshake failed (origin.websocket).",
                logged,
                StringComparison.Ordinal);
            Assert.DoesNotContain(Canary, logged, StringComparison.Ordinal);
        }

        [Fact]
        public async Task PlainWebSocketOrigin401RelaysEachHeaderValueWithoutBody()
        {
            const string BodyCanary = "plain-websocket-body-canary";
            await using LoopbackOrigin origin =
                await LoopbackOrigin.StartAsync(
                    async context =>
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                        context.Response.Headers["X-Origin-Handshake"] = "denied";
                        context.Response.Headers["Origin"] = "http://origin-response.invalid";
                        context.Response.Headers["Set-Cookie"] = new Microsoft.Extensions.Primitives.StringValues(
                        [
                            "one=1",
                            "two=2",
                        ]);
                        await context.Response.WriteAsync(BodyCanary, context.RequestAborted);
                    },
                    useWebSockets: true).WaitAsync(Deadline);
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            string authority = $"127.0.0.1:{origin.Port}";

            string response = await SendRawHttpRequestAsync(
                harness,
                $"GET ws://{authority}/refused HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: Upgrade\r\n" +
                "Upgrade: websocket\r\n" +
                "Sec-WebSocket-Version: 13\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");

            Assert.StartsWith("HTTP/1.1 401 ", response, StringComparison.Ordinal);
            Assert.Contains("X-Origin-Handshake: denied\r\n", response, StringComparison.Ordinal);
            Assert.Contains("Origin: http://origin-response.invalid\r\n", response, StringComparison.Ordinal);
            Assert.Contains("Set-Cookie: one=1\r\n", response, StringComparison.Ordinal);
            Assert.Contains("Set-Cookie: two=2\r\n", response, StringComparison.Ordinal);
            Assert.Equal(2, response.Split("Set-Cookie:", StringSplitOptions.None).Length - 1);
            Assert.DoesNotContain(BodyCanary, response, StringComparison.Ordinal);
            Assert.Contains("Content-Length: 0\r\n", response, StringComparison.Ordinal);
            Assert.Single(origin.Requests);
        }

        [Fact]
        public async Task DirectWebSocketIgnoresSharedHttpTimeoutPath()
        {
            await using LoopbackOrigin origin =
                await LoopbackOrigin.StartAsync(EchoOneWebSocketAsync, useWebSockets: true).WaitAsync(Deadline);
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress(new ImmediateTimeoutHandler()))
                    .WaitAsync(Deadline);
            using ClientWebSocket client = harness.CreateWebSocket();
            var uri = new Uri($"ws://127.0.0.1:{origin.Port}/direct-baseline");

            await client.ConnectAsync(uri, CancellationToken.None).WaitAsync(Deadline);
            await client.SendAsync(
                new ArraySegment<byte>("baseline"u8.ToArray()),
                WebSocketMessageType.Text,
                true,
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(
                "baseline"u8.ToArray(),
                await ReceiveMessageAsync(client, CancellationToken.None).WaitAsync(Deadline));
        }

        private static async Task<IReadOnlyCollection<LogEntry>>
            ExerciseTunnelCloseAsync(bool originCloses)
        {
            var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeOrigin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOrigin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var origin = new TcpTestServer(async (_, token) =>
            {
                accepted.TrySetResult();
                if (originCloses)
                {
                    await closeOrigin.Task.WaitAsync(token);
                    return;
                }
                await releaseOrigin.Task.WaitAsync(token);
            });
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port, TunnelOverread));
            await using var harness =
                await RegressionProxyHarness.StartAsync(
                    CreateUpstreamEgress(gateway),
                    ConfigureBypass).WaitAsync(Deadline);
            var client = await OpenOpaqueTunnelAsync(harness, origin.Port, TunnelOverread).WaitAsync(Deadline);
            try
            {
                await accepted.Task.WaitAsync(Deadline);
                if (originCloses)
                {
                    closeOrigin.TrySetResult();
                    byte[] buffer = new byte[1];
                    Assert.Equal(
                        0,
                        await client.GetStream().ReadAsync(
                            buffer.AsMemory(),
                            CancellationToken.None).AsTask().WaitAsync(Deadline));
                    try
                    {
                        await client.GetStream().WriteAsync(
                            "x"u8.ToArray().AsMemory(),
                            CancellationToken.None).AsTask().WaitAsync(Deadline);
                    }
                    catch (IOException)
                    {
                    }
                    catch (SocketException)
                    {
                    }
                }
                else
                {
                    client.Dispose();
                    client = null;
                }
                await harness.StopAsync().WaitAsync(Deadline);
            }
            finally
            {
                closeOrigin.TrySetResult();
                releaseOrigin.TrySetResult();
                client?.Dispose();
            }
            return harness.Logs.ToArray();
        }

        private static async Task<IReadOnlyCollection<LogEntry>>
            ExerciseBackpressuredRelayAsync(bool stopCapture)
        {
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFlood = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var origin = new TcpTestServer(
                (client, token) => FloodUntilBackpressuredAsync(client, stalled, releaseFlood, token));
            await using var gateway = new LoopbackGateway(_ => new GatewayPlan.Forward(origin.Port, TunnelOverread));
            var harness =
                await RegressionProxyHarness.StartAsync(
                    CreateUpstreamEgress(gateway),
                    ConfigureBypass).WaitAsync(Deadline);
            TcpClient client = null;
            try
            {
                client = await OpenOpaqueTunnelAsync(harness, origin.Port, TunnelOverread).WaitAsync(Deadline);
                await stalled.Task.WaitAsync(Deadline);

                NetworkStream stream = client.GetStream();
                client.Client.Shutdown(SocketShutdown.Send);
                await gateway.WaitForConnectionClosedAsync().WaitAsync(Deadline);
                Task stopping = stopCapture ? harness.StopAsync() : Task.CompletedTask;
                await stream.CopyToAsync(Stream.Null, CancellationToken.None).WaitAsync(Deadline);
                await stopping.WaitAsync(Deadline);
                if (!stopCapture)
                {
                    await harness.StopAsync().WaitAsync(Deadline);
                }
            }
            finally
            {
                releaseFlood.TrySetResult();
                client?.Dispose();
                await harness.DisposeAsync().AsTask().WaitAsync(Deadline);
            }
            return harness.Logs.ToArray();
        }

        private static async Task FloodUntilBackpressuredAsync(
            TcpClient client,
            TaskCompletionSource stalled,
            TaskCompletionSource release,
            CancellationToken cancellationToken)
        {
            client.Client.SendBufferSize = 4096;
            NetworkStream stream = client.GetStream();
            var payload = new byte[64 * 1024];
            while (true)
            {
                Task write = stream.WriteAsync(payload.AsMemory(), cancellationToken).AsTask();
                try
                {
                    await write.WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
                catch (TimeoutException)
                {
                    stalled.TrySetResult();
                    await release.Task.WaitAsync(cancellationToken);
                    try
                    {
                        await write.WaitAsync(cancellationToken);
                    }
                    catch (Exception exception) when (
                        exception is IOException or
                            SocketException or
                            OperationCanceledException or
                            ObjectDisposedException)
                    {
                    }
                    return;
                }
            }
        }

        private static void ConfigureBypass(WebServiceProxy proxy)
        {
            var bypass = new BypassListModel();
            Assert.True(bypass.Add("*"));
            proxy.BypassList = bypass;
        }

        private static async Task<TcpClient> OpenOpaqueTunnelAsync(
            RegressionProxyHarness harness,
            int originPort,
            byte[] expectedOverread = null)
        {
            var client = new TcpClient();
            client.ReceiveBufferSize = 4096;
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
                NetworkStream stream = client.GetStream();
                byte[] request =
                    System.Text.Encoding.ASCII.GetBytes(
                        $"CONNECT 127.0.0.1:{originPort} HTTP/1.1\r\n" + $"Host: 127.0.0.1:{originPort}\r\n\r\n");
                await stream.WriteAsync(request.AsMemory(), CancellationToken.None).AsTask().WaitAsync(Deadline);
                RequestHead response = await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline);
                Assert.StartsWith(
                    "HTTP/1.1 200 ",
                    System.Text.Encoding.ASCII.GetString(response.Bytes),
                    StringComparison.Ordinal);
                await AssertOverreadAsync(stream, response.Overread, expectedOverread ?? Array.Empty<byte>());
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private static async Task<string> ReadHttpHeadTextAsync(Stream stream)
        {
            RequestHead head = await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline);
            Assert.True(head.Overread.IsEmpty);
            return System.Text.Encoding.ASCII.GetString(head.Bytes);
        }

        private static async Task<string> ReadBodiedResponseHeadTextAsync(Stream stream)
        {
            RequestHead head = await ReadHeadAsync(stream, CancellationToken.None).WaitAsync(Deadline);
            return System.Text.Encoding.ASCII.GetString(head.Bytes);
        }

        private static Task<LoopbackOrigin> FixedLengthOriginAsync(
            int? maxRequestHeadersTotalSize = null,
            int? maxRequestLineSize = null) =>
            LoopbackOrigin.StartAsync(
                async context =>
                {
                    byte[] body = "ok"u8.ToArray();
                    context.Response.ContentLength = body.Length;
                    await context.Response.Body.WriteAsync(body, context.RequestAborted);
                },
                useTls: true,
                maxRequestHeadersTotalSize: maxRequestHeadersTotalSize,
                maxRequestLineSize: maxRequestLineSize);

        private static async Task WaitForReservedBytesAsync(ProxyRequestBufferBudget budget, long expected)
        {
            DateTime deadline = DateTime.UtcNow + Deadline;
            while (budget.ReservedBytes != expected && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10));
            }
            Assert.Equal(expected, budget.ReservedBytes);
        }

        private static async Task<InterceptedTlsConnection>
            OpenInterceptedTlsAsync(RegressionProxyHarness harness, int originPort)
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, harness.Port).WaitAsync(Deadline);
                NetworkStream stream = client.GetStream();
                string authority = $"127.0.0.1:{originPort}";
                await stream.WriteAsync(
                    System.Text.Encoding.ASCII.GetBytes(
                        $"CONNECT {authority} HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n"),
                    CancellationToken.None).AsTask().WaitAsync(Deadline);
                Assert.StartsWith(
                    "HTTP/1.1 200 ",
                    await ReadHttpHeadTextAsync(stream).WaitAsync(Deadline),
                    StringComparison.Ordinal);
                var tls = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, _) => true);
                await tls.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = "127.0.0.1",
                        ApplicationProtocols =
                        [
                            SslApplicationProtocol.Http11,
                        ],
                    },
                    CancellationToken.None).WaitAsync(Deadline);
                return new(client, tls);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private static async Task<string>
            ReadResponseHeadOrEofAsync(Stream stream)
        {
            using var head = new MemoryStream();
            var next = new byte[1];
            while (head.Length < 64 * 1024)
            {
                int read = await stream.ReadAsync(next, CancellationToken.None).AsTask().WaitAsync(Deadline);
                if (read == 0)
                {
                    return head.Length == 0 ? null : System.Text.Encoding.ASCII.GetString(head.ToArray());
                }
                head.WriteByte(next[0]);
                int length = checked((int)head.Length);
                if (head.Length >= 4 && head.GetBuffer()[length - 4] == '\r' && head.GetBuffer()[length - 3] == '\n' &&
                    head.GetBuffer()[length - 2] == '\r' &&
                    head.GetBuffer()[length - 1] == '\n')
                {
                    return System.Text.Encoding.ASCII.GetString(head.ToArray());
                }
            }
            Assert.Fail("The intercepted response head exceeded 64 KiB.");
            return null;
        }

        private static async Task<string>
            ReadFixedLengthResponseAsync(Stream stream)
        {
            string head = await ReadResponseHeadOrEofAsync(stream);
            Assert.NotNull(head);
            string lengthLine =
                head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Single(line =>
                        line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            Assert.True(int.TryParse(lengthLine[(lengthLine.IndexOf(':') + 1)..].Trim(), out int length));
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, CancellationToken.None).AsTask().WaitAsync(Deadline);
            return head;
        }

        private static byte[] CompatibilityRequest(string scenario, string authority, ProxyRequestReadPolicy policy)
        {
            string request = scenario switch
            {
                "control" =>
                    "GET /control HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: X-Hop, close\r\n" +
                    "X-Hop: v\r\n\r\n",
                "http10" =>
                    "GET /http10 HTTP/1.0\r\n" + $"Host: {authority}\r\n" + "Connection: X-Hop\r\n" +
                    "X-Hop: v\r\n\r\n",
                "lf-head" =>
                    "GET /lf-head HTTP/1.1\n" + $"Host: {authority}\n" + "Connection: X-Hop, close\n" + "X-Hop: v\n\n",
                "content-length-over" =>
                    "POST /length-over HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Content-Length: 17\r\n" +
                    "Connection: close\r\n\r\n" +
                    "12345678901234567",
                "chunked-over" =>
                    "POST /chunked-over HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Transfer-Encoding: chunked\r\n" +
                    "Connection: close\r\n\r\n" +
                    "11\r\n12345678901234567\r\n" +
                    "0\r\n\r\n",
                "head-over" =>
                    "GET /head-over HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X-Pad: " +
                    new string('a', policy.MaxHeaderBytes + 1) +
                    "\r\nConnection: close\r\n\r\n",
                "fields-over" =>
                    "GET /fields-over HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                    string.Concat(Enumerable.Range(0, 99).Select(index => $"X-{index}: v\r\n")) +
                    "Connection: close\r\n\r\n",
                "chunk-size-lf" =>
                    "POST /chunk-size-lf HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Transfer-Encoding: chunked\r\n" +
                    "Connection: close\r\n\r\n" +
                    "1\nx\r\n0\r\n\r\n",
                "valid-then-chunk-size-lf" =>
                    "GET /valid-prefix HTTP/1.1\r\n" + $"Host: {authority}\r\n\r\n" +
                    "POST /chunk-size-lf HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n" +
                    "Transfer-Encoding: chunked\r\n" +
                    "Connection: close\r\n\r\n" +
                    "1\nx\r\n0\r\n\r\n",
                "space-before-colon" =>
                    "GET /space-before-colon HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X-A : 1\r\n" +
                    "Connection: close\r\n\r\n",
                "transfer-and-length" =>
                    "POST /transfer-and-length HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                    "Transfer-Encoding: chunked\r\n" +
                    "Content-Length: 4\r\n" +
                    "Connection: close\r\n\r\n" +
                    "4\r\ntest\r\n0\r\n\r\n",
                "leading-crlf" =>
                    "\r\nGET /leading-crlf HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: close\r\n\r\n",
                "trailing-crlf" =>
                    "POST /trailing-crlf HTTP/1.0\r\n" + $"Host: {authority}\r\n" + "Content-Length: 4\r\n\r\n" +
                    "test\r\n",
                "double-space" =>
                    "GET /double-space  HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: close\r\n\r\n",
                "non-token-header" =>
                    "GET /non-token HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X(A): 1\r\n" +
                    "Connection: close\r\n\r\n",
                "content-length-plus" =>
                    "POST /length-plus HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Content-Length: +4\r\n" +
                    "Connection: close\r\n\r\n" +
                    "test",
                "content-length-leading-zero" =>
                    "POST /length-zero HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Content-Length: 04\r\n" +
                    "Connection: close\r\n\r\n" +
                    "test",
                "utf8-header" =>
                    "GET /utf8 HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X-U: café\r\n" + "Connection: close\r\n\r\n",
                "vertical-tab-value" =>
                    "GET /vertical-tab HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X-V: a\v\r\n" +
                    "Connection: close\r\n\r\n",
                "long-chunk-extension" =>
                    "POST /chunk-extension HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Transfer-Encoding: chunked\r\n" +
                    "Connection: close\r\n\r\n" +
                    "5;e=" +
                    new string('a', 9 * 1024) +
                    "\r\nhello\r\n0\r\n\r\n",
                "slash-name" =>
                    "GET /slash-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X/Y: 1\r\nConnection: close\r\n\r\n",
                "at-name" =>
                    "GET /at-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X@Y: 1\r\nConnection: close\r\n\r\n",
                "bracket-name" =>
                    "GET /bracket-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                    "X[1]: 1\r\nConnection: close\r\n\r\n",
                "ctl-name" =>
                    "GET /ctl-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                    "X\u0001Y: 1\r\nConnection: close\r\n\r\n",
                "del-name" =>
                    "GET /del-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" +
                    "X\u007fY: 1\r\nConnection: close\r\n\r\n",
                "space-name" =>
                    "GET /space-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X Y: 1\r\nConnection: close\r\n\r\n",
                "nul-name" =>
                    "GET /nul-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "X\0Y: 1\r\nConnection: close\r\n\r\n",
                "nonascii-name" =>
                    "GET /nonascii-name HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Xé: 1\r\nConnection: close\r\n\r\n",
                "cr-lead" =>
                    "\rGET /cr HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: close\r\n\r\n",
                "crcrlf-lead" =>
                    "\r\r\nGET /crcrlf HTTP/1.1\r\n" + $"Host: {authority}\r\n" + "Connection: close\r\n\r\n",
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            return (
                scenario == "utf8-header"
                    ? System.Text.Encoding.UTF8
                    : scenario == "nonascii-name" ? System.Text.Encoding.Latin1 : System.Text.Encoding.ASCII)
                .GetBytes(request);
        }

        private sealed class InterceptedTlsConnection(TcpClient client, SslStream stream) : IDisposable
        {
            internal SslStream Stream { get; } = stream;

            public void Dispose()
            {
                Stream.Dispose();
                client.Dispose();
            }
        }

        private static async Task AssertOverreadAsync(Stream stream, ReadOnlyMemory<byte> overread, byte[] expected)
        {
            var actual = new byte[expected.Length];
            int copied = Math.Min(overread.Length, actual.Length);
            overread.Span[..copied].CopyTo(actual);
            while (copied < actual.Length)
            {
                int read = await stream.ReadAsync(
                    actual.AsMemory(copied),
                    CancellationToken.None).AsTask().WaitAsync(Deadline);
                Assert.NotEqual(0, read);
                copied += read;
            }

            Assert.Equal(expected, actual);
        }

        private sealed class DirectProvenanceOnlyEgress : ICaptureEgress
        {
            public EgressProvenance Provenance => EgressProvenance.Direct;
            public TimeSpan Timeout => TimeSpan.FromSeconds(1);

            public bool IsGatewayLoop(IEnumerable<string> via) => false;

            public Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                HttpCompletionOption completionOption,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<ClientWebSocket> OpenWebSocketAsync(
                Uri uri,
                IReadOnlyList<KeyValuePair<string, string>> headers,
                IReadOnlyList<string> subProtocols,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<CaptureEgressTunnel> OpenTunnelAsync(
                OriginAuthority authority,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class FailingUpstreamWebSocketEgress(Exception failure) : ICaptureEgress
        {
            public EgressProvenance Provenance => EgressProvenance.Upstream;
            public TimeSpan Timeout => TimeSpan.FromSeconds(1);

            public bool IsGatewayLoop(IEnumerable<string> via) => false;

            public Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                HttpCompletionOption completionOption,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<ClientWebSocket> OpenWebSocketAsync(
                Uri uri,
                IReadOnlyList<KeyValuePair<string, string>> headers,
                IReadOnlyList<string> subProtocols,
                CancellationToken cancellationToken) => Task.FromException<ClientWebSocket>(failure);

            public Task<CaptureEgressTunnel> OpenTunnelAsync(
                OriginAuthority authority,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private static void ForceFinalization()
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }

        private sealed class UnobservedExceptionScope : IDisposable
        {
            private readonly ConcurrentQueue<Exception> _exceptions = new();

            internal UnobservedExceptionScope() => TaskScheduler.UnobservedTaskException += OnUnobserved;

            internal IReadOnlyCollection<Exception> Exceptions => _exceptions.ToArray();

            public void Dispose() => TaskScheduler.UnobservedTaskException -= OnUnobserved;

            private void OnUnobserved(object sender, UnobservedTaskExceptionEventArgs args)
            {
                foreach (Exception exception in args.Exception.Flatten().InnerExceptions)
                {
                    _exceptions.Enqueue(exception);
                }
                args.SetObserved();
            }
        }

        private sealed class ImmediateTimeoutHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken) =>
                Task.FromException<HttpResponseMessage>(new TaskCanceledException("Synthetic shared HTTP timeout."));
        }
    }
}
