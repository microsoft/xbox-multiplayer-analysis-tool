// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Operations.Processes;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests
{
    public class WebSocketProxyTests
    {
        [Theory]
        [InlineData("http://example.test/socket", "ws://example.test/socket")]
        [InlineData("https://example.test/socket", "wss://example.test/socket")]
        [InlineData("https://example.test:8443/socket?token=1", "wss://example.test:8443/socket?token=1")]
        public void CreateUpstreamUri_PreservesEndpointAndMapsScheme(string source, string expected)
        {
            Uri result = WebSocketProxy.CreateUpstreamUri(new Uri(source));

            Assert.Equal(expected, result.AbsoluteUri);
        }

        [Fact]
        public void IsWebSocketUpgrade_RequiresUpgradeAndConnectionHeaders()
        {
            var request = CreateValidRequest();
            request.Headers["Upgrade"] = "websocket";
            request.Headers["Connection"] = "keep-alive, Upgrade";

            Assert.True(WebSocketProxy.IsWebSocketUpgrade(request));

            request.Headers["Connection"] = "keep-alive";
            Assert.False(WebSocketProxy.IsWebSocketUpgrade(request));
        }

        [Theory]
        [InlineData("POST", "HTTP/1.1", "13", "dGhlIHNhbXBsZSBub25jZQ==")]
        [InlineData("GET", "HTTP/1.0", "13", "dGhlIHNhbXBsZSBub25jZQ==")]
        [InlineData("GET", "HTTP/1.1", "12", "dGhlIHNhbXBsZSBub25jZQ==")]
        [InlineData("GET", "HTTP/1.1", "13", "not-base64")]
        [InlineData("GET", "HTTP/1.1", "13", "dG9vLXNob3J0")]
        public void IsValidHandshake_RejectsInvalidRfc6455Requests(
            string method,
            string version,
            string webSocketVersion,
            string key)
        {
            ClientRequest request = CreateValidRequest();
            request.Method = method;
            request.Version = version;
            request.Headers["Sec-WebSocket-Version"] = webSocketVersion;
            request.Headers["Sec-WebSocket-Key"] = key;

            Assert.False(WebSocketProxy.IsValidHandshake(request));
        }

        [Fact]
        public void IsValidHandshake_AcceptsRfc6455Request()
        {
            Assert.True(WebSocketProxy.IsValidHandshake(CreateValidRequest()));
        }

        [Fact]
        public void CreateSecWebSocketAcceptKey_UsesRfc6455Algorithm()
        {
            string result = WebSocketProxy.CreateSecWebSocketAcceptKey("dGhlIHNhbXBsZSBub25jZQ==");

            Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", result);
        }

        [Fact]
        public void GetRequestedSubprotocols_ParsesCommaSeparatedValues()
        {
            var request = new ClientRequest();
            request.Headers["Sec-WebSocket-Protocol"] = "chat, superchat";

            Assert.Equal(
                new[] { "chat", "superchat" },
                WebSocketProxy.GetRequestedSubprotocols(request));
        }

        [Fact]
        public void PublishMessage_RaisesDirectionTypeAndPayload()
        {
            var proxy = new WebSocketProxy(PassiveCaptureEgress.Instance);
            WebSocketMessageEventArgs received = null;
            proxy.WebSocketMessage += (_, args) => received = args;
            byte[] payload = Encoding.UTF8.GetBytes("hello");

            proxy.PublishMessage(
                connectionID: 42,
                requestNumber: 7,
                fromHost: true,
                WebSocketMessageType.Text,
                payload);

            Assert.NotNull(received);
            Assert.Equal(42, received.ConnectionID);
            Assert.Equal(7, received.RequestNumber);
            Assert.True(received.FromHost);
            Assert.Equal(WebSocketMessageType.Text, received.MessageType);
            Assert.Equal(payload, received.Message);
        }

        [Fact]
        public void PublishMessageAndOpened_PreserveProcessContext()
        {
            var proxy = new WebSocketProxy(PassiveCaptureEgress.Instance);
            var context = new ClientProcessContext(
                Guid.NewGuid(),
                42,
                new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 50180),
                new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 8080),
                DateTimeOffset.UtcNow,
                Stopwatch.GetTimestamp());
            context.Publish(
                new ClientProcessInfo("game.exe", 4455, DateTimeOffset.UtcNow.AddMinutes(-1), ClientProcessStatus.Local)
            );
            WebSocketOpenedEventArgs opened = null;
            WebSocketMessageEventArgs message = null;
            var rowKey = new CaptureRowKey(Guid.NewGuid(), 1, 7, 7);
            proxy.WebSocketOpened += (_, args) => opened = args;
            proxy.WebSocketMessage += (_, args) => message = args;

            Assert.True(proxy.PublishOpened(42, 7,
                    "ws://example.test/socket",
                    null,
                    context));
            proxy.PublishMessage(
                42,
                7,
                false,
                WebSocketMessageType.Text,
                "hello"u8.ToArray(),
                processContext: context,
                rowKey: rowKey);

            Assert.Same(context, opened.ProcessContext);
            Assert.Same(context, message.ProcessContext);
            Assert.Equal(rowKey, message.RowKey);
        }

        [Fact]
        public void PublishOpened_HonorsSubscriberRejection()
        {
            var proxy = new WebSocketProxy(PassiveCaptureEgress.Instance);
            proxy.WebSocketOpened += (_, args) => args.AcceptConnection = false;

            bool accepted = proxy.PublishOpened(
                connectionID: 42,
                requestNumber: 7,
                remoteEndPoint: "wss://example.test/socket",
                subProtocol: "chat");

            Assert.False(accepted);
        }

        [Fact]
        public void GetNonWebSocketServerHeaders_RemovesHandshakeHeaders()
        {
            IReadOnlyDictionary<string, IEnumerable<string>> headers =
                new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Sec-WebSocket-Protocol"] = new[] { "chat" },
                    ["Sec-WebSocket-Accept"] = new[] { "accept" },
                    ["X-Custom"] = new[] { "value" }
                };

            HeaderCollection result = WebSocketProxy.GetNonWebSocketServerHeaders(headers);

            Assert.Equal(string.Empty, result["Sec-WebSocket-Protocol"]);
            Assert.Equal(string.Empty, result["Sec-WebSocket-Accept"]);
            Assert.Equal("value", result["X-Custom"]);
        }

        [Fact]
        public void FailedUpgradeHeadersRelayOriginWithoutBodyMetadata()
        {
            IReadOnlyDictionary<string, IEnumerable<string>> headers =
                new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Connection"] = new[] { "close" },
                    ["Content-Length"] = new[] { "6" },
                    ["Origin"] = new[]
                    {
                        "https://origin-response.invalid",
                    },
                    ["Set-Cookie"] = new[]
                    {
                        "one=1",
                        "two=2",
                    },
                    ["X-Origin-Handshake"] = new[] { "denied" },
                };

            HeaderCollection result = WebSocketProxy.GetFailedUpgradeHeaders(headers);

            Assert.Equal("https://origin-response.invalid", result["Origin"]);
            Assert.Equal("denied", result["X-Origin-Handshake"]);
            Assert.Equal(new[] { "one=1", "two=2" }, result.GetHeaderValuesAsList("Set-Cookie"));
            Assert.Equal(string.Empty, result["Content-Length"]);
            Assert.Equal(string.Empty, result["Connection"]);
        }

        [Fact]
        public void AppendCapturedPayload_TruncatesAtConfiguredLimit()
        {
            using var captured = new MemoryStream();
            byte[] first = { 1, 2, 3 };
            byte[] second = { 4, 5, 6 };

            bool firstTruncated = WebSocketProxy.AppendCapturedPayload(captured, first, first.Length, 5);
            bool secondTruncated = WebSocketProxy.AppendCapturedPayload(captured, second, second.Length, 5);

            Assert.False(firstTruncated);
            Assert.True(secondTruncated);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, captured.ToArray());
        }

        [Fact]
        public async Task DirectHandshakeFailureLogsTheOriginalExceptionMessage()
        {
            var inner = new IOException("inner-message-must-not-replace-the-original");
            var original = new WebSocketException("original-handshake-message", inner);
            await using var egress = new FailingWebSocketEgress(
                EgressProvenance.Direct,
                new CaptureWebSocketConnectException(new ClientWebSocket(), original));

            string logged = await RunFailedHandshakeAsync(egress);

            Assert.Contains(
                $"Upstream WebSocket handshake failed: {original.Message}",
                logged,
                StringComparison.Ordinal);
            Assert.DoesNotContain(inner.Message, logged, StringComparison.Ordinal);
        }

        [Fact]
        public async Task GatewayHandshakeFailureUsesRouteDiagnosticWording()
        {
            await using var egress = new FailingWebSocketEgress(
                EgressProvenance.Upstream,
                new GatewayEgressException(GatewayEgressFailure.Refused));

            string logged = await RunFailedHandshakeAsync(egress);

            Assert.Contains(
                "The request failed on the configured gateway route (gateway.refused).",
                logged,
                StringComparison.Ordinal);
            Assert.DoesNotContain("The configured gateway failed", logged, StringComparison.Ordinal);
        }

        private static async Task<string> RunFailedHandshakeAsync(ICaptureEgress egress)
        {
            using var log = new MemoryStream();
            using var logger = new Logger();
            logger.InitLog(log, LogLevel.DEBUG);
            var proxy = new WebSocketProxy(egress);
            using var client = new MemoryStream();

            await proxy.StartWebSocketProxy(
                42,
                new Uri("http://example.test/socket"),
                client,
                CreateValidRequest(),
                logger,
                null,
                CancellationToken.None);
            logger.CloseLog();

            return Encoding.UTF8.GetString(log.ToArray());
        }

        private static ClientRequest CreateValidRequest()
        {
            var request = new ClientRequest
            {
                Method = "GET",
                Version = "HTTP/1.1"
            };
            request.Headers["Upgrade"] = "websocket";
            request.Headers["Connection"] = "Upgrade";
            request.Headers["Sec-WebSocket-Version"] = "13";
            request.Headers["Sec-WebSocket-Key"] = "dGhlIHNhbXBsZSBub25jZQ==";
            return request;
        }

        private sealed class FailingWebSocketEgress(EgressProvenance provenance, Exception failure) : ICaptureEgress
        {
            public EgressProvenance Provenance { get; } = provenance;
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
    }
}
