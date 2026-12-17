// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Http;
using XMAT.DataAbstractionLayer;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class PlainConnectCaptureTests
    {
        private static readonly TimeSpan Deadline =
            TimeSpan.FromSeconds(15);

        [Fact]
        public async Task PlainMessagesPopulateCaptureTabAndRecordHttpScheme()
        {
            using var timeout =
                new CancellationTokenSource(Deadline);
            byte[] payload =
                "plain capture"u8.ToArray();
            await using var origin =
                await LoopbackOrigin.StartAsync(
                    async context =>
                    {
                        using WebSocket socket =
                            await context.WebSockets
                                .AcceptWebSocketAsync();
                        var buffer = new byte[64];
                        WebSocketReceiveResult message =
                            await socket.ReceiveAsync(
                                buffer,
                                timeout.Token);
                        await socket.SendAsync(
                            new ArraySegment<byte>(
                                buffer,
                                0,
                                message.Count),
                            message.MessageType,
                            true,
                            timeout.Token);
                        await socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "done",
                            timeout.Token);
                    },
                    useWebSockets: true);
            using var certificate =
                ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture =
                await LiveProxyCapture.StartAsync(certificate);
            var displayed =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            CaptureUiApplicationFixture.RunOnApplication(
                _ =>
                {
                    capture.Controller.WebSocketMessages
                        .CollectionChanged +=
                            (_, _) =>
                            {
                                if (capture.Controller
                                    .WebSocketMessages.Count == 2)
                                {
                                    displayed.TrySetResult();
                                }
                            };
                });
            using var client =
                new ClientWebSocket();
            client.Options.Proxy =
                new WebProxy(
                    $"http://127.0.0.1:{capture.Port}");

            await client.ConnectAsync(
                new Uri(
                    $"ws://127.0.0.1:{origin.Port}/socket"),
                timeout.Token);
            await client.SendAsync(
                payload,
                WebSocketMessageType.Text,
                true,
                timeout.Token);
            var echo = new byte[64];
            WebSocketReceiveResult received =
                await client.ReceiveAsync(
                    echo,
                    timeout.Token);

            Assert.Equal(
                payload,
                echo.AsSpan(0, received.Count).ToArray());
            await displayed.Task.WaitAsync(timeout.Token);
            client.Abort();
            await capture.Controller.StopProxyAsync()
                .WaitAsync(LiveProxyCapture.StopBudget);

            IDataRecord request =
                capture.RowFor("/socket");
            Assert.Equal(
                "http",
                request.Str(
                    WebServiceCaptureMethod
                        .FieldKey_RequestScheme));
            Assert.Equal(
                "127.0.0.1",
                request.Str(
                    WebServiceCaptureMethod
                        .FieldKey_RequestHost));
            Assert.Equal(
                origin.Port.ToString(
                    CultureInfo.InvariantCulture),
                request.Str(
                    WebServiceCaptureMethod
                        .FieldKey_RequestPort));
            Assert.Equal(
                Uri.UriSchemeHttp,
                Assert.Single(
                    capture.RowsForMethod("CONNECT"))
                    .Str(
                        WebServiceCaptureMethod
                            .FieldKey_RequestScheme));

            CaptureUiApplicationFixture.RunOnApplication(
                _ =>
                {
                    var messages =
                        capture.Controller.WebSocketMessages;
                    Assert.Equal(2, messages.Count);
                    Assert.Single(
                        messages,
                        message => message.FromHost);
                    Assert.Single(
                        messages,
                        message => !message.FromHost);
                    Assert.All(
                        messages,
                        message =>
                        {
                            Assert.Equal(
                                payload,
                                message.Payload);
                            Assert.Equal(
                                "Text",
                                message.MessageType);
                            Assert.NotEqual(
                                Guid.Empty,
                                message.RowKey.SourceId);
                        });
                    Assert.Equal(
                        messages[0].RowKey,
                        messages[1].RowKey);
                    Assert.Contains(
                        capture.Controller
                            .SelectedWebSocketMessage,
                        messages);
                });
        }

        [Fact]
        public async Task CleartextHttpRequestInsideConnectIsCapturedAndAnswered()
        {
            await using var origin =
                await LoopbackOrigin.StartAsync();
            using var certificate =
                ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture =
                await LiveProxyCapture.StartAsync(certificate);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                capture.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            string authority =
                $"127.0.0.1:{origin.Port}";
            string requestTarget =
                $"/inside-connect?next=http://localhost:{origin.Port}/elsewhere";

            await WriteAsciiAsync(
                stream,
                $"CONNECT {authority} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n\r\n",
                timeout.Token);
            string connectResponse =
                await ReadHeadersAsync(
                    stream,
                    timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                connectResponse,
                StringComparison.Ordinal);

            await WriteAsciiAsync(
                stream,
                $"GET {requestTarget} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n" +
                "Connection: close\r\n\r\n",
                timeout.Token);
            string response =
                await ReadToEndAsync(
                    stream,
                    timeout.Token);

            Assert.Contains(
                "HTTP/1.1 200",
                response,
                StringComparison.Ordinal);
            Assert.Contains(
                "origin-ok",
                response,
                StringComparison.Ordinal);
            Assert.Equal(
                requestTarget,
                Assert.Single(origin.Requests).Path);

            await capture.Controller.StopProxyAsync()
                .WaitAsync(LiveProxyCapture.StopBudget);
            IDataRecord request =
                Assert.Single(
                    capture.RowsForMethod("GET"));
            Assert.Equal(
                requestTarget,
                request.Str(
                    WebServiceCaptureMethod
                        .FieldKey_RequestPath));
            Assert.Equal(
                "http",
                request.Str(
                    WebServiceCaptureMethod
                        .FieldKey_RequestScheme));
            Assert.Equal(
                "127.0.0.1",
                request.Str(
                    WebServiceCaptureMethod
                        .FieldKey_RequestHost));
            Assert.Equal(
                origin.Port.ToString(
                    CultureInfo.InvariantCulture),
                request.Str(
                    WebServiceCaptureMethod
                        .FieldKey_RequestPort));
            Assert.Equal(
                Uri.UriSchemeHttp,
                Assert.Single(
                    capture.RowsForMethod("CONNECT"))
                    .Str(
                        WebServiceCaptureMethod
                            .FieldKey_RequestScheme));
        }

        [Fact]
        public async Task CleartextRequestInsideConnectUsesAutoResponder()
        {
            await using var origin =
                await LoopbackOrigin.StartAsync();
            var webProxy =
                new WebServiceProxy();
            string url =
                origin.Url("/mocked-inside-connect");
            webProxy.AutoResponder.Add(
                new AutoResponderRule(
                    url,
                    "GET",
                    202,
                    string.Empty,
                    "mocked",
                    0));
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    webProxy);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            string authority =
                $"127.0.0.1:{origin.Port}";

            await WriteAsciiAsync(
                stream,
                $"CONNECT {authority} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            await WriteAsciiAsync(
                stream,
                "GET /mocked-inside-connect HTTP/1.1\r\n" +
                $"Host: {authority}\r\n" +
                "Connection: close\r\n\r\n",
                timeout.Token);
            string response =
                await ReadToEndAsync(
                    stream,
                    timeout.Token);

            Assert.Contains(
                "HTTP/1.1 202",
                response,
                StringComparison.Ordinal);
            Assert.Contains(
                "mocked",
                response,
                StringComparison.Ordinal);
            Assert.Empty(
                origin.Requests);
            Assert.Equal(
                Uri.UriSchemeHttp,
                Assert.Single(
                    proxy.CapturedRequests)
                    .Scheme);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SilentOrClosingClientLeavesNoTunnelRegistration(
            bool closeClient)
        {
            var logs =
                new ConcurrentQueue<(
                    LogLevel Level,
                    string Message)>();
            ProxyRequestReadPolicy policy =
                ProxyRequestReadPolicy.Default with
                {
                    HeaderDeadline =
                        TimeSpan.FromMilliseconds(300),
                };
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    requestPolicy: policy,
                    logObserver: (_, level, message) =>
                        logs.Enqueue((level, message)));
            proxy.ConnectionHandler.LogObserver =
                (level, message) =>
                    logs.Enqueue((level, message));
            using var timeout =
                new CancellationTokenSource(
                    TimeSpan.FromSeconds(5));
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();

            await WriteAsciiAsync(
                stream,
                "CONNECT 127.0.0.1:9 HTTP/1.1\r\n" +
                "Host: 127.0.0.1:9\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);

            if (closeClient)
            {
                client.Dispose();
            }
            else
            {
                var buffer = new byte[1];
                Assert.Equal(
                    0,
                    await stream.ReadAsync(
                        buffer,
                        timeout.Token));
            }
            await WaitUntilAsync(
                () =>
                    InterceptedTunnelCount(
                        proxy.ConnectionHandler) == 0,
                timeout.Token);
            await WaitUntilAsync(
                () =>
                    TrackedSslConnectionCount(
                        proxy.Proxy) == 0,
                timeout.Token);

            Assert.DoesNotContain(
                logs,
                entry => entry.Level == LogLevel.FATAL);
        }

        [Fact]
        public async Task CleartextRequestInsideConnectHonorsPathBlock()
        {
            const string rule =
                "127.0.0.1/plain-connect-blocked/*";
            await using var origin =
                await LoopbackOrigin.StartAsync();
            using var certificate =
                ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture =
                await LiveProxyCapture.StartAsync(certificate);
            Assert.True(
                capture.Controller.BlockList.Add(rule));
            try
            {
                using var timeout =
                    new CancellationTokenSource(Deadline);
                using var client =
                    new TcpClient();
                await client.ConnectAsync(
                    IPAddress.Loopback,
                    capture.Port,
                    timeout.Token);
                using NetworkStream stream =
                    client.GetStream();
                string authority =
                    $"127.0.0.1:{origin.Port}";

                await WriteAsciiAsync(
                    stream,
                    $"CONNECT {authority} HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n\r\n",
                    timeout.Token);
                Assert.StartsWith(
                    "HTTP/1.1 200",
                    await ReadHeadersAsync(
                        stream,
                        timeout.Token),
                    StringComparison.Ordinal);

                await WriteAsciiAsync(
                    stream,
                    "GET /plain-connect-blocked/item HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n" +
                    "Connection: close\r\n\r\n",
                    timeout.Token);
                await ReadToEndAllowResetAsync(
                    stream,
                    timeout.Token);

                Assert.Empty(origin.Requests);
                IDataRecord request =
                    capture.RowFor(
                        "/plain-connect-blocked/item");
                Assert.Equal(
                    "http",
                    request.Str(
                        WebServiceCaptureMethod
                            .FieldKey_RequestScheme));
                Assert.Equal(
                    Uri.UriSchemeHttp,
                    Assert.Single(
                        capture.RowsForMethod("CONNECT"))
                        .Str(
                            WebServiceCaptureMethod
                                .FieldKey_RequestScheme));
            }
            finally
            {
                Assert.True(
                    capture.Controller.BlockList.Remove(rule));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CleartextTunnelRejectsAuthorityMismatchWithoutOriginContact(
            bool absoluteTarget)
        {
            await using var origin =
                await LoopbackOrigin.StartAsync();
            using var certificate =
                ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture =
                await LiveProxyCapture.StartAsync(certificate);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                capture.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            string authority =
                $"127.0.0.1:{origin.Port}";

            await WriteAsciiAsync(
                stream,
                $"CONNECT {authority} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);

            string target =
                absoluteTarget
                    ? $"http://localhost:{origin.Port}/mismatch"
                    : "/mismatch";
            string host =
                $"localhost:{origin.Port}";
            await WriteAsciiAsync(
                stream,
                $"GET {target} HTTP/1.1\r\n" +
                $"Host: {host}\r\n" +
                "Connection: close\r\n\r\n",
                timeout.Token);
            string response =
                await ReadToEndAsync(
                    stream,
                    timeout.Token);

            Assert.Contains(
                " 421 ",
                response,
                StringComparison.Ordinal);
            Assert.Empty(
                origin.Requests);
            await capture.Controller.StopProxyAsync()
                .WaitAsync(LiveProxyCapture.StopBudget);
            Assert.Empty(
                capture.RowsForMethod("GET"));
            Assert.Equal(
                Uri.UriSchemeHttps,
                Assert.Single(
                    capture.RowsForMethod("CONNECT"))
                    .Str(
                        WebServiceCaptureMethod
                            .FieldKey_RequestScheme));
        }

        [Fact]
        public async Task CleartextTunnelRechecksAuthorityAfterRequestPolicy()
        {
            await using var origin =
                await LoopbackOrigin.StartAsync();
            var webProxy =
                new WebServiceProxy
                {
                    WebRequestPolicyAsync =
                        (request, _) =>
                        {
                            request.Request.Host =
                                "localhost";
                            return Task.FromResult(true);
                        },
                };
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    webProxy);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            string authority =
                $"127.0.0.1:{origin.Port}";

            await WriteAsciiAsync(
                stream,
                $"CONNECT {authority} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            await WriteAsciiAsync(
                stream,
                "GET /changed-by-policy HTTP/1.1\r\n" +
                $"Host: {authority}\r\n" +
                "Connection: close\r\n\r\n",
                timeout.Token);

            Assert.Contains(
                " 421 ",
                await ReadToEndAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            Assert.Empty(
                origin.Requests);
        }

        [Fact]
        public async Task CleartextTunnelRejectsMalformedInnerAuthority()
        {
            await using var origin =
                await LoopbackOrigin.StartAsync();
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync();
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            string authority =
                $"127.0.0.1:{origin.Port}";

            await WriteAsciiAsync(
                stream,
                $"CONNECT {authority} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            await WriteAsciiAsync(
                stream,
                "GET /malformed HTTP/1.1\r\n" +
                "Host: bad:port\r\n" +
                "Connection: close\r\n\r\n",
                timeout.Token);

            Assert.Contains(
                " 400 ",
                await ReadToEndAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            Assert.Empty(
                origin.Requests);
        }

        [Fact]
        public async Task UnregisteredPrivateHttpListenerCannotReachOrigin()
        {
            await using var origin =
                await LoopbackOrigin.StartAsync();
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync();
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                PlainInterceptedPort(
                    proxy.ConnectionHandler),
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();

            await WriteAsciiAsync(
                stream,
                "GET /private-listener HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{origin.Port}\r\n" +
                "Connection: close\r\n\r\n",
                timeout.Token);
            string response =
                await ReadToEndAsync(
                    stream,
                    timeout.Token);

            Assert.Contains(
                " 502 ",
                response,
                StringComparison.Ordinal);
            Assert.Empty(
                origin.Requests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task InvalidTlsAndHttp2PrefacesNeverReachPlainOrigin(
            bool tlsPrefix)
        {
            var logs =
                new ConcurrentQueue<(
                    LogLevel Level,
                    string Message)>();
            await using var origin =
                await LoopbackOrigin.StartAsync();
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    logObserver: (_, level, message) =>
                        logs.Enqueue((level, message)));
            proxy.ConnectionHandler.LogObserver =
                (level, message) =>
                    logs.Enqueue((level, message));
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            string authority =
                $"127.0.0.1:{origin.Port}";

            await WriteAsciiAsync(
                stream,
                $"CONNECT {authority} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);

            byte[] preface =
                tlsPrefix
                    ? new byte[]
                    {
                        0x16,
                        0x03,
                        0x03,
                        0x00,
                        0x01,
                        0x00,
                    }
                    : "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8
                        .ToArray();
            await stream.WriteAsync(
                preface,
                timeout.Token);
            await stream.FlushAsync(
                timeout.Token);
            await ReadToEndAllowResetAsync(
                stream,
                timeout.Token);
            await WaitUntilAsync(
                () =>
                    InterceptedTunnelCount(
                        proxy.ConnectionHandler) == 0,
                timeout.Token);
            await WaitUntilAsync(
                () =>
                    TrackedSslConnectionCount(
                        proxy.Proxy) == 0,
                timeout.Token);

            Assert.Empty(
                origin.Requests);
            Assert.Empty(
                proxy.CapturedRequests);
            Assert.DoesNotContain(
                logs,
                entry => entry.Level == LogLevel.FATAL);
        }

        [Fact]
        public async Task ConnectIsTrackedBeforeInitialSslPolicyCompletes()
        {
            var started =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var release =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var webProxy =
                new WebServiceProxy
                {
                    SslConnectionRequestPolicyAsync =
                        async (_, _) =>
                        {
                            started.TrySetResult();
                            await release.Task;
                            return true;
                        },
                };
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    webProxy);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();

            await WriteAsciiAsync(
                stream,
                "CONNECT 127.0.0.1:9 HTTP/1.1\r\n" +
                "Host: 127.0.0.1:9\r\n\r\n",
                timeout.Token);
            await started.Task.WaitAsync(
                timeout.Token);
            Assert.Equal(
                1,
                TrackedSslConnectionCount(
                    webProxy));
            int rechecked = 0;
            try
            {
                await webProxy.RecheckSslConnectionsAsync(
                    (_, _) =>
                    {
                        Interlocked.Increment(
                            ref rechecked);
                        return Task.FromResult(false);
                    },
                    action => action(),
                    timeout.Token);
            }
            finally
            {
                release.TrySetResult();
            }

            Assert.Equal(
                1,
                rechecked);
            await AssertConnectionClosedAsync(
                stream,
                timeout.Token);
        }

        [Fact]
        public async Task CleartextTunnelIsRemovedFromSslRecheck()
        {
            var started =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var release =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            await using var origin =
                await LoopbackOrigin.StartAsync(
                    async context =>
                    {
                        started.TrySetResult();
                        await release.Task.WaitAsync(
                            context.RequestAborted);
                        await context.Response.WriteAsync(
                            "released",
                            context.RequestAborted);
                    });
            var webProxy =
                new WebServiceProxy();
            int completedSsl = 0;
            int failedSsl = 0;
            webProxy.CompletedSslConnectionRequest +=
                (_, _) =>
                    Interlocked.Increment(
                        ref completedSsl);
            webProxy.FailedSslConnectionRequest +=
                (_, _) =>
                    Interlocked.Increment(
                        ref failedSsl);
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    webProxy);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            string authority =
                $"127.0.0.1:{origin.Port}";

            await WriteAsciiAsync(
                stream,
                $"CONNECT {authority} HTTP/1.1\r\n" +
                $"Host: {authority}\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            await WriteAsciiAsync(
                stream,
                "GET /held HTTP/1.1\r\n" +
                $"Host: {authority}\r\n" +
                "Connection: close\r\n\r\n",
                timeout.Token);
            await started.Task.WaitAsync(
                timeout.Token);

            int rechecked = 0;
            Assert.Equal(
                0,
                TrackedSslConnectionCount(
                    webProxy));
            await webProxy.RecheckSslConnectionsAsync(
                (_, _) =>
                {
                    Interlocked.Increment(
                        ref rechecked);
                    return Task.FromResult(false);
                },
                action => action(),
                timeout.Token);
            Assert.Equal(
                0,
                rechecked);

            release.TrySetResult();
            Assert.Contains(
                "released",
                await ReadToEndAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            Assert.Equal(
                0,
                completedSsl);
            Assert.Equal(
                0,
                failedSsl);
            Assert.Same(
                Assert.Single(
                    proxy.CapturedSslProcessContexts),
                Assert.Single(
                    proxy.CapturedRequestProcessContexts));
        }

        [Fact]
        public async Task BypassedTunnelRemainsTrackedForSslRecheck()
        {
            using var origin =
                new TcpListener(
                    IPAddress.Loopback,
                    0);
            origin.Start();
            int originPort =
                ((IPEndPoint)origin.LocalEndpoint)
                    .Port;
            var webProxy =
                new WebServiceProxy
                {
                    BypassList =
                        new BypassListModel(),
                };
            Assert.True(
                webProxy.BypassList.Add(
                    "127.0.0.1"));
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    webProxy);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();

            await WriteAsciiAsync(
                stream,
                $"CONNECT 127.0.0.1:{originPort} HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{originPort}\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            using TcpClient accepted =
                await origin.AcceptTcpClientAsync(
                    timeout.Token);
            int rechecked = 0;
            Assert.Equal(
                1,
                TrackedSslConnectionCount(
                    webProxy));

            await webProxy.RecheckSslConnectionsAsync(
                (_, _) =>
                {
                    Interlocked.Increment(
                        ref rechecked);
                    return Task.FromResult(false);
                },
                action => action(),
                timeout.Token);

            Assert.Equal(
                1,
                rechecked);
            await AssertConnectionClosedAsync(
                stream,
                timeout.Token);
        }

        [Fact]
        public async Task CaptureStopCancelsTunnelProtocolDetection()
        {
            using var certificate =
                ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture =
                await LiveProxyCapture.StartAsync(certificate);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                capture.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();

            await WriteAsciiAsync(
                stream,
                "CONNECT 127.0.0.1:9 HTTP/1.1\r\n" +
                "Host: 127.0.0.1:9\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);

            await capture.Controller.StopProxyAsync()
                .WaitAsync(timeout.Token);
            await AssertConnectionClosedAsync(
                stream,
                timeout.Token);
        }

        [Fact]
        public async Task ConnectPolicyAndLiveRecheckUseTypedIpv6ClientAddress()
        {
            var initialClientAddress =
                new TaskCompletionSource<string>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var webProxy =
                new WebServiceProxy
                {
                    SslConnectionRequestPolicyAsync =
                        (request, _) =>
                        {
                            initialClientAddress
                                .TrySetResult(
                                    request.ClientIP);
                            return Task.FromResult(true);
                        },
                };
            await using ProxyTestHarness proxy =
                await ProxyTestHarness.StartAsync(
                    webProxy,
                    listenAddress:
                        IPAddress.IPv6Loopback);
            using var timeout =
                new CancellationTokenSource(Deadline);
            using var client =
                new TcpClient(
                    AddressFamily.InterNetworkV6);
            await client.ConnectAsync(
                IPAddress.IPv6Loopback,
                proxy.Port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();

            await WriteAsciiAsync(
                stream,
                "CONNECT 127.0.0.1:9 HTTP/1.1\r\n" +
                "Host: 127.0.0.1:9\r\n\r\n",
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await ReadHeadersAsync(
                    stream,
                    timeout.Token),
                StringComparison.Ordinal);
            string recheckedClientAddress =
                null;
            await webProxy.RecheckSslConnectionsAsync(
                (request, _) =>
                {
                    recheckedClientAddress =
                        request.ClientIP;
                    return Task.FromResult(true);
                },
                action => action(),
                timeout.Token);

            string expected =
                IPAddress.IPv6Loopback.ToString();
            Assert.Equal(
                expected,
                await initialClientAddress.Task
                    .WaitAsync(timeout.Token));
            Assert.Equal(
                expected,
                recheckedClientAddress);
        }

        private static async Task WriteAsciiAsync(
            Stream stream,
            string value,
            CancellationToken cancellationToken)
        {
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(value),
                cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        private static async Task<string> ReadHeadersAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            using var response =
                new MemoryStream();
            var buffer = new byte[1];
            while (response.Length < 64 * 1024)
            {
                int read =
                    await stream.ReadAsync(
                        buffer,
                        cancellationToken);
                if (read == 0)
                {
                    break;
                }

                response.WriteByte(buffer[0]);
                if (response.Length >= 4)
                {
                    byte[] bytes =
                        response.GetBuffer();
                    int end =
                        checked((int)response.Length);
                    if (bytes[end - 4] == '\r' &&
                        bytes[end - 3] == '\n' &&
                        bytes[end - 2] == '\r' &&
                        bytes[end - 1] == '\n')
                    {
                        return Encoding.ASCII.GetString(
                            bytes,
                            0,
                            end);
                    }
                }
            }

            throw new IOException(
                "The proxy did not send a complete response header.");
        }

        private static async Task<string> ReadToEndAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            using var response =
                new MemoryStream();
            await stream.CopyToAsync(
                response,
                cancellationToken);
            return Encoding.ASCII.GetString(
                response.ToArray());
        }

        private static async Task<string>
            ReadToEndAllowResetAsync(
                Stream stream,
                CancellationToken cancellationToken)
        {
            using var response =
                new MemoryStream();
            try
            {
                await stream.CopyToAsync(
                    response,
                    cancellationToken);
            }
            catch (IOException)
            {
                return Encoding.ASCII.GetString(
                    response.ToArray());
            }

            return Encoding.ASCII.GetString(
                response.ToArray());
        }

        private static async Task AssertConnectionClosedAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            try
            {
                Assert.Equal(
                    0,
                    await stream.ReadAsync(
                        new byte[1],
                        cancellationToken));
            }
            catch (IOException)
            {
                return;
            }
        }

        private static async Task WaitUntilAsync(
            Func<bool> condition,
            CancellationToken cancellationToken)
        {
            while (!condition())
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(20),
                    cancellationToken);
            }
        }

        private static int InterceptedTunnelCount(
            ForwardProxyConnectionHandler handler)
        {
            FieldInfo registryField =
                typeof(ForwardProxyConnectionHandler)
                    .GetField(
                        "_interceptedTunnels",
                        BindingFlags.Instance |
                        BindingFlags.NonPublic);
            var registry =
                Assert.IsType<InterceptedTunnelRegistry>(
                    registryField.GetValue(handler));
            FieldInfo tunnelsField =
                typeof(InterceptedTunnelRegistry)
                    .GetField(
                        "_tunnels",
                        BindingFlags.Instance |
                        BindingFlags.NonPublic);
            object tunnels =
                tunnelsField.GetValue(registry);
            PropertyInfo countProperty =
                tunnels.GetType().GetProperty(
                    "Count");
            return Assert.IsType<int>(
                countProperty.GetValue(tunnels));
        }

        private static int PlainInterceptedPort(
            ForwardProxyConnectionHandler handler)
        {
            FieldInfo hostField =
                typeof(ForwardProxyConnectionHandler)
                    .GetField(
                        "_interceptedHost",
                        BindingFlags.Instance |
                        BindingFlags.NonPublic);
            var host =
                Assert.IsType<InterceptedHttpHost>(
                hostField.GetValue(handler));
            PropertyInfo plainPortProperty =
                typeof(InterceptedHttpHost)
                    .GetProperty(
                        "PlainPort",
                        BindingFlags.Instance |
                        BindingFlags.NonPublic);
            Assert.NotNull(
                plainPortProperty);
            return Assert.IsType<int>(
                plainPortProperty.GetValue(host));
        }

        private static int TrackedSslConnectionCount(
            WebServiceProxy proxy)
        {
            FieldInfo connectionsField =
                typeof(WebServiceProxy)
                    .GetField(
                        "_sslConnections",
                        BindingFlags.Instance |
                        BindingFlags.NonPublic);
            object connections =
                connectionsField.GetValue(proxy);
            PropertyInfo countProperty =
                connections.GetType().GetProperty(
                    "Count");
            return Assert.IsType<int>(
                countProperty.GetValue(connections));
        }
    }
}
