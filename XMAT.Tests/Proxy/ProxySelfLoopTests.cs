// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.DataAbstractionLayer;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XMAT.Tests.Proxy.ResponseStreamingTests;

namespace XMAT.Tests.Proxy
{
    // XMAT serves nothing on its own listener, so the proxy answers a request aimed there with 508 Loop Detected,
    // recorded as proxy-generated. Every upstream is a counting stand-in.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ProxySelfLoopTests
    {
        private const string OwnListenerWarning = "targets this proxy's own listener";
        private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task AbsoluteFormRequestForTheListener_IsAnsweredWith508()
        {
            var origin = new CallCounter();
            var warnings = new ConcurrentQueue<string>();
            await using ProxyTestHarness harness = await StartProxyAsync(origin, warnings);
            Task<HttpResponseEventArgs> refusal = LoopRefusal(harness.Proxy);

            // Reading to the end of the stream also shows that the proxy closes the connection after refusing.
            RawResponse response = await SendRawThroughProxyAsync(harness.Port, harness.Port, "HTTP/1.1");

            Assert.StartsWith("HTTP/1.1 508", response.StatusLine, StringComparison.Ordinal);
            Assert.Equal("0", response.Header("Content-Length"));
            Assert.Equal("close", response.Header("Connection"), ignoreCase: true);
            Assert.Equal(string.Empty, response.Body);
            HttpResponseEventArgs recorded = await refusal.WaitAsync(Budget);
            Assert.True(recorded.ResponseForwarded);
            Assert.Equal("Loop Detected", recorded.Response.StatusDescription);
            Assert.Equal(ResponseIntervention.ProxyGenerated, recorded.CaptureIntervention);
            Assert.EndsWith("/raw", recorded.Request.Path, StringComparison.Ordinal);
            AssertWarned(warnings);
            Assert.Equal(0, origin.Calls);
        }

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("localhost")]
        public async Task ADeviceSendingStraightToTheListener_IsRefused(string host)
        {
            var origin = new CallCounter();
            var warnings = new ConcurrentQueue<string>();
            await using ProxyTestHarness harness = await StartProxyAsync(origin, warnings);
            using HttpClient client = harness.CreateClient();

            using HttpResponseMessage response = await client.GetAsync(new Uri($"http://{host}:{harness.Port}/x"));

            Assert.Equal(HttpStatusCode.LoopDetected, response.StatusCode);
            AssertWarned(warnings);
            Assert.Equal(0, origin.Calls);
        }

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("localhost")]
        public async Task ConnectToTheListener_IsRefusedBeforeATunnelOpens(string host)
        {
            var origin = new CallCounter();
            var warnings = new ConcurrentQueue<string>();
            await using ProxyTestHarness harness = await StartProxyAsync(origin, warnings);
            string authority = $"{host}:{harness.Port}";

            RawResponse response = await SendRawAsync(
                harness.Port,
                $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");

            Assert.StartsWith("HTTP/1.1 508", response.StatusLine, StringComparison.Ordinal);
            Assert.Single(harness.CapturedSslProcessContexts);
            AssertWarned(warnings);
            Assert.Equal(0, origin.Calls);
        }

        [Theory]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task TunnelledRequestNamingTheListener_IsRefused(string route)
        {
            (Version version, _) = Route(route);
            var origin = new CallCounter();
            var warnings = new ConcurrentQueue<string>();
            await using ProxyTestHarness harness = await StartProxyAsync(origin, warnings);
            using HttpClient client = harness.CreateClient();
            using HttpRequestMessage request = NewRequest(HttpMethod.Get, "https://loop-control.test/x", version);
            request.Headers.Host = $"127.0.0.1:{harness.Port}";

            using HttpResponseMessage response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.LoopDetected, response.StatusCode);
            Assert.Equal(version, response.Version);
            AssertWarned(warnings);
            Assert.Equal(0, origin.Calls);
        }

        [Theory]
        [InlineData("http11")]
        [InlineData("https2")]
        public async Task OrdinaryTargets_StillReachTheOrigin(string route)
        {
            (Version version, bool tls) = Route(route);
            var origin = new CallCounter();
            var warnings = new ConcurrentQueue<string>();
            await using ProxyTestHarness harness = await StartProxyAsync(origin, warnings);
            using HttpClient client = harness.CreateClient();
            using HttpRequestMessage request = NewRequest(
                HttpMethod.Get, (tls ? "https" : "http") + "://ordinary.test/x", version);

            using HttpResponseMessage response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("ok", await response.Content.ReadAsStringAsync());
            Assert.Equal(1, origin.Calls);
            AssertNotWarned(warnings);
        }

        // Only the listener's own address and port is refused; other ports and addresses name something else.
        [Fact]
        public async Task OtherPortsAndAddresses_AreForwarded()
        {
            var origin = new CallCounter();
            var warnings = new ConcurrentQueue<string>();
            await using ProxyTestHarness harness = await StartProxyAsync(origin, warnings);
            string[] authorities =
            [
                $"127.0.0.1:{harness.Port - 1}",
                $"127.0.0.2:{harness.Port}",
                $"0.0.0.0:{harness.Port}",
            ];

            foreach (string authority in authorities)
            {
                RawResponse response = await SendRawAsync(
                    harness.Port,
                    $"GET http://{authority}/x HTTP/1.1\r\nHost: {authority}\r\n\r\n");
                Assert.StartsWith("HTTP/1.1 200", response.StatusLine, StringComparison.Ordinal);
            }

            Assert.Equal(authorities.Length, origin.Calls);
            AssertNotWarned(warnings);
        }

        [Fact]
        public async Task AutoResponderRuleForTheListener_StillAnswersLocally()
        {
            var origin = new CallCounter();
            var warnings = new ConcurrentQueue<string>();
            await using ProxyTestHarness harness = await StartProxyAsync(origin, warnings);
            string authority = $"127.0.0.1:{harness.Port}";
            harness.Proxy.AutoResponder.Add(new AutoResponderRule($"http://{authority}/raw", "GET", 200, "", "mocked", 0));

            RawResponse response = await SendRawAsync(
                harness.Port,
                $"GET http://{authority}/raw HTTP/1.1\r\nHost: {authority}\r\n\r\n");

            Assert.StartsWith("HTTP/1.1 200", response.StatusLine, StringComparison.Ordinal);
            Assert.Equal("mocked", response.DecodedBody ?? response.Body);
            Assert.Equal(0, origin.Calls);
            AssertNotWarned(warnings);
        }

        [Fact]
        public async Task LiveCapture_RecordsTheRefusalAsProxyGenerated()
        {
            var origin = new CallCounter();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(
                certificate,
                () => new CountingOrigin(origin));
            using HttpClient client = capture.CreateClient();

            using HttpResponseMessage response = await client.GetAsync(new Uri($"http://127.0.0.1:{capture.Port}/loop"));
            // Stopping the capture waits until the proxy has recorded every response it sent.
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            Assert.Equal(HttpStatusCode.LoopDetected, response.StatusCode);
            var row = new ProxyConnectionModel(capture.RowFor("/loop"));
            Assert.Equal("508", row.Status);
            Assert.Equal(ResponseIntervention.ProxyGenerated, row.ResponseIntervention);
            Assert.True(row.HasRecordedResponseTimestamp);
            Assert.Equal(0, origin.Calls);
            Assert.Empty(capture.Warnings);
        }

        private static async Task<ProxyTestHarness> StartProxyAsync(CallCounter origin, ConcurrentQueue<string> warnings)
        {
            ProxyTestHarness harness = await ProxyTestHarness.StartAsync(
                logObserver: (_, level, message) => Collect(warnings, level, message),
                upstreamHandler: new CountingOrigin(origin));
            harness.ConnectionHandler.LogObserver = (level, message) => Collect(warnings, level, message);
            return harness;
        }

        private static void Collect(ConcurrentQueue<string> warnings, LogLevel level, string message)
        {
            if (level == LogLevel.WARN)
                warnings.Enqueue(message);
        }

        private static Task<HttpResponseEventArgs> LoopRefusal(WebServiceProxy proxy)
        {
            var refusal = new TaskCompletionSource<HttpResponseEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.ReceivedWebResponse += (_, args) =>
            {
                if (args.ProxyGenerated && args.Response?.Status == "508")
                    _ = refusal.TrySetResult(args);
            };
            return refusal.Task;
        }

        private static void AssertWarned(ConcurrentQueue<string> warnings) =>
            Assert.Contains(warnings, message => message.Contains(OwnListenerWarning, StringComparison.Ordinal));

        private static void AssertNotWarned(ConcurrentQueue<string> warnings) =>
            Assert.DoesNotContain(warnings, message => message.Contains(OwnListenerWarning, StringComparison.Ordinal));

        // Stops once the head and the framed body arrive, whether or not the proxy keeps the connection open.
        private static async Task<RawResponse> SendRawAsync(int port, string requestText)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            NetworkStream stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(requestText));
            var received = new StringBuilder();
            var buffer = new byte[8192];
            using var timeout = new CancellationTokenSource(Budget);
            try
            {
                int read;
                while (!IsComplete(received.ToString()) && (read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                    received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The proxy did not finish the response: {received}");
            }
            return RawResponse.Parse(received.ToString());
        }

        private static bool IsComplete(string raw)
        {
            int end = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0)
                return false;
            string body = raw[(end + 4)..];
            foreach (string line in raw[..end].Split("\r\n").Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon < 0)
                    continue;
                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    return body.Length >= int.Parse(value, CultureInfo.InvariantCulture);
                if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    return body.EndsWith("0\r\n\r\n", StringComparison.Ordinal);
            }
            return false;
        }

        private sealed class CallCounter
        {
            private int _calls;

            public int Calls => Volatile.Read(ref _calls);

            public void Increment() => _ = Interlocked.Increment(ref _calls);
        }

        private sealed class CountingOrigin(CallCounter counter) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                _ = request;
                _ = cancellationToken;
                counter.Increment();
                return Task.FromResult(Ok());
            }

            private static HttpResponseMessage Ok()
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok"),
                };
                return response;
            }
        }
    }
}
