// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;
using Xunit.Abstractions;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class Http3ProxySupportTests : IAsyncLifetime
    {
        private readonly WebServiceProxy _proxy = new(applicationDiagnostics: false)
        {
            ResponseStreaming = new ResponseStreamingOptions { AutoStreamMediaAndEvents = false }
        };
        private readonly X509Certificate2 _certificate = ProxyTestHarness.CreateCertificate();
        private readonly string _logPath = Path.Join(Path.GetTempPath(), $"xmat-http3-{Guid.NewGuid():N}.log");
        private readonly ConcurrentQueue<ClientRequest> _requests = new();
        private readonly ConcurrentQueue<ServerResponse> _responses = new();
        private int _port;
        private readonly ITestOutputHelper _output;

        public Http3ProxySupportTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            Assert.True(QuicListener.IsSupported && QuicConnection.IsSupported,
                "Native HTTP/3 tests require a QUIC-capable Windows installation and MsQuic.");
            _port = ProxyTestHarness.GetAvailableProxyPort();
            _proxy.InterceptedCertificateOverride = _ => _certificate;
            _proxy.ReceivedWebRequest += (_, args) => _requests.Enqueue(args.Request);
            _proxy.ReceivedWebResponse += (_, args) => _responses.Enqueue(args.Response);
            await _proxy.StartProxyAsync(new WebServiceProxyOptions(CaptureGatewayConfiguration.Direct)
            {
                Port = _port,
                ListenAddress = IPAddress.Loopback,
                LogFilePath = _logPath,
                CurrentLogLevel = LogLevel.DEBUG
            });
        }

        public async Task DisposeAsync()
        {
            try
            {
                using (_certificate)
                {
                    await _proxy.StopProxyAsync();
                    if (File.Exists(_logPath))
                        _output.WriteLine(await File.ReadAllTextAsync(_logPath));
                }
            }
            finally
            {
                File.Delete(_logPath);
            }
        }

        [Theory]
        [InlineData("GET", "", "127.0.0.1")]
        [InlineData("GET", "", "[::1]")]
        [InlineData("POST", "native-quic-upload", "localhost")]
        public async Task NativeHttp3_CapturesRequestsAndResponsesOnBothQuicLegs(string method, string body, string originAddress)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var origin = await StartHttp3OriginAsync();
            using HttpClient client = CreateNativeClient();
            using (var probe = new HttpRequestMessage(HttpMethod.Get, $"https://{originAddress}:{origin.Port}/probe")
            {
                Version = HttpVersion.Version30,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            })
            using (HttpResponseMessage direct = await client.SendAsync(probe, timeout.Token))
            {
                Assert.Equal(HttpVersion.Version30, direct.Version);
                Assert.Equal("HTTP/3", direct.Headers.GetValues("X-Origin-Protocol").Single());
            }

            using HttpRequestMessage request = CreateNativeRequest(origin.Port, method, "/capture?via=quic");
            if (method == "POST")
                request.Content = new StringContent(body);
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(HttpVersion.Version30, response.Version);
            Assert.Equal("HTTP/3", response.Headers.GetValues("X-Origin-Protocol").Single());
            Assert.Equal("native-origin", await response.Content.ReadAsStringAsync(timeout.Token));
            ClientRequest capturedRequest = Assert.Single(_requests);
            Assert.Equal("HTTP/3", capturedRequest.Version);
            Assert.Equal(method, capturedRequest.Method);
            Assert.Equal("/capture?via=quic", capturedRequest.Path);
            Assert.Equal(body, System.Text.Encoding.UTF8.GetString(capturedRequest.BodyBytes));
            ServerResponse capturedResponse = Assert.Single(_responses);
            Assert.Equal("HTTP/3", capturedResponse.Version);
            Assert.Equal(capturedRequest.RequestNumber, capturedResponse.RequestNumber);
            Assert.Equal("native-origin", System.Text.Encoding.UTF8.GetString(capturedResponse.BodyBytes));
        }

        [Fact]
        public async Task NativeHttp3_ConcurrentStreamsShareOneTlsPolicyAndRemainCapturedAfterAltSvc()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int arrivals = 0;
            int policies = 0;
            var connections = new ConcurrentQueue<int>();
            _proxy.ReceivedInitialConnection += (_, args) => connections.Enqueue(args.ConnectionID);
            _proxy.SslConnectionRequestPolicyAsync = async (_, token) =>
            {
                Interlocked.Increment(ref policies);
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                return true;
            };
            await using var origin = await LoopbackOrigin.StartAsync(async context =>
            {
                if (Interlocked.Increment(ref arrivals) == 3)
                    arrived.TrySetResult();
                await arrived.Task.WaitAsync(context.RequestAborted);
                context.Response.Headers["Alt-Svc"] = $"h3=\":{context.Connection.LocalPort}\"";
                await context.Response.WriteAsync(context.Request.Path);
            }, useTls: true, useHttp3: true);
            using HttpClient client = CreateNativeClient();
            Task<string>[] sends = Enumerable.Range(0, 3).Select(async index =>
            {
                using HttpRequestMessage request = CreateNativeRequest(origin.Port, path: $"/stream-{index}");
                using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.False(response.Headers.Contains("Alt-Svc"));
                return await response.Content.ReadAsStringAsync(timeout.Token);
            }).ToArray();
            Assert.Equal(new[] { "/stream-0", "/stream-1", "/stream-2" }, await Task.WhenAll(sends));
            using HttpRequestMessage later = CreateNativeRequest(origin.Port, path: "/after-alt-svc");
            using HttpResponseMessage laterResponse = await client.SendAsync(later, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, laterResponse.StatusCode);
            Assert.Equal(4, _requests.Count);
            Assert.Equal(4, _responses.Count);
            Assert.All(_responses, response => Assert.NotNull(response.Headers["Alt-Svc"]));
            Assert.Single(connections);
            Assert.Equal(1, policies);
        }

        [Fact]
        public async Task NativeHttp3_RequestAndResponsePoliciesEditTheForwardedMessages()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _proxy.WebRequestPolicyAsync = (args, _) =>
            {
                args.Request.Headers["X-Request-Script"] = "edited";
                args.Request.BodyBytes = "scripted-upload"u8.ToArray();
                return Task.FromResult(true);
            };
            _proxy.WebResponsePolicyAsync = (args, _) =>
            {
                args.Response.BodyBytes = "scripted-response"u8.ToArray();
                return Task.FromResult(true);
            };
            await using var origin = await StartHttp3OriginAsync();
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port, "POST");
            request.Content = new StringContent("original");
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("scripted-response", await response.Content.ReadAsStringAsync(timeout.Token));
            ObservedRequest received = Assert.Single(origin.Requests);
            Assert.Equal("edited", received.Headers["X-Request-Script"]);
            Assert.Equal("scripted-upload", System.Text.Encoding.UTF8.GetString(received.Body));
        }

        [Fact]
        public async Task NativeHttp3_SslPolicyRejectionDoesNotReachTheOrigin()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var origin = await StartHttp3OriginAsync();
            _proxy.SslConnectionRequestPolicyAsync = (args, _) =>
            {
                Assert.Equal("localhost", args.Request.Host);
                Assert.Equal(origin.Port, args.Request.Port);
                return Task.FromResult(false);
            };
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, timeout.Token));
            Assert.Empty(origin.Requests);
            Assert.Empty(_requests);
        }

        [Fact]
        public async Task NativeHttp3_BypassedHostIsNotIntercepted()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _proxy.BypassList = new BypassListModel();
            _proxy.BypassList.Add("localhost");
            await using var origin = await StartHttp3OriginAsync();
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, timeout.Token));
            Assert.Empty(origin.Requests);
            Assert.Empty(_requests);
        }

        [Fact]
        public async Task NativeHttp3_BypassAllAtStartupCanBeRemovedWithoutRestarting()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _proxy.StopProxyAsync();
            _proxy.BypassList = new BypassListModel();
            Assert.True(_proxy.BypassList.Add("*"));
            await _proxy.StartProxyAsync(new WebServiceProxyOptions(CaptureGatewayConfiguration.Direct)
            {
                Port = _port,
                ListenAddress = IPAddress.Loopback,
                LogFilePath = _logPath,
                CurrentLogLevel = LogLevel.DEBUG
            });
            await using var origin = await StartHttp3OriginAsync();
            using (HttpClient bypassed = CreateNativeClient())
            using (HttpRequestMessage request = CreateNativeRequest(origin.Port))
                await Assert.ThrowsAsync<HttpRequestException>(() => bypassed.SendAsync(request, timeout.Token));
            Assert.True(_proxy.BypassList.Remove("*"));
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage allowed = CreateNativeRequest(origin.Port);
            using HttpResponseMessage response = await client.SendAsync(allowed, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(HttpVersion.Version30, response.Version);
            Assert.Single(origin.Requests);
        }

        [Fact]
        public async Task NativeHttp3_CanBeDisabledWithoutRequiringAUdpPort()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _proxy.StopProxyAsync();
            _port = ProxyTestHarness.GetAvailableProxyPort();
            using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                ExclusiveAddressUse = true
            };
            occupied.Bind(new IPEndPoint(IPAddress.Loopback, _port));
            await _proxy.StartProxyAsync(new WebServiceProxyOptions(CaptureGatewayConfiguration.Direct)
            {
                Port = _port,
                ListenAddress = IPAddress.Loopback,
                LogFilePath = _logPath,
                CurrentLogLevel = LogLevel.DEBUG,
                DisableHttp3 = true
            });
            await using var origin = await LoopbackOrigin.StartAsync();
            using var client = new HttpClient(new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{_port}")
            });
            Assert.Equal("origin-ok", await client.GetStringAsync(origin.Url("/tcp-still-works"), timeout.Token));
            Assert.Single(_requests);
        }

        [Fact]
        public async Task NativeHttp3_LiveSslPolicyChangeClosesTheActiveQuicConnection()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _proxy.ConnectionClosed += (_, _) => closed.TrySetResult();
            await using var origin = await StartHttp3OriginAsync();
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port);
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await _proxy.RecheckSslConnectionsAsync((_, _) => Task.FromResult(false), action => action(), timeout.Token);
            await closed.Task.WaitAsync(timeout.Token);
            Assert.Single(_requests);
        }

        [Fact]
        public async Task NativeHttp3_StreamingRetainsTrailersAndOnlyTheBoundedCapturePrefix()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _proxy.ResponseStreaming = new ResponseStreamingOptions { StreamAllResponses = true, CaptureLimitBytes = 8 };
            var captured = new TaskCompletionSource<ServerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _proxy.ReceivedWebResponse += (_, args) => captured.TrySetResult(args.Response);
            byte[] body = Enumerable.Range(0, 65536).Select(index => (byte)index).ToArray();
            await using var origin = await LoopbackOrigin.StartAsync(async context =>
            {
                context.Response.DeclareTrailer("X-Completed");
                await context.Response.Body.WriteAsync(body, context.RequestAborted);
                context.Response.AppendTrailer("X-Completed", "yes");
            }, useTls: true, useHttp3: true);
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port);
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
            Assert.Equal(body, await response.Content.ReadAsByteArrayAsync(timeout.Token));
            Assert.Equal("yes", response.TrailingHeaders.GetValues("X-Completed").Single());
            ServerResponse stored = await captured.Task.WaitAsync(timeout.Token);
            Assert.Equal("HTTP/3", stored.Version);
            Assert.Equal(body.Take(8), stored.BodyBytes);
            Assert.Equal(8, stored.CaptureTruncatedAt);
            Assert.Equal("yes", stored.Trailers["X-Completed"]);
        }

        [Fact]
        public async Task NativeHttp3_TcpOnlyOriginIsReportedAsFailureRatherThanHttp3Success()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var captured = new TaskCompletionSource<ServerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _proxy.ReceivedWebResponse += (_, args) => captured.TrySetResult(args.Response);
            await using var origin = await LoopbackOrigin.StartAsync(useTls: true);
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port);
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Empty(origin.Requests);
            Assert.Equal("502", (await captured.Task.WaitAsync(timeout.Token)).Status);
        }

        [Fact]
        public async Task NativeHttp3_StopCancelsAnInFlightRequestAndClosesItsConnectionOnce()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int closes = 0;
            _proxy.ConnectionClosed += (_, _) => Interlocked.Increment(ref closes);
            await using var origin = await LoopbackOrigin.StartAsync(async context =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
            }, useTls: true, useHttp3: true);
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port);
            Task<HttpResponseMessage> pending = client.SendAsync(request, timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
            await _proxy.StopProxyAsync().WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<HttpRequestException>(() => pending);
            Assert.Equal(1, closes);
            Assert.False(_proxy.HasOutstandingResources);
        }

        [Fact]
        public async Task NativeHttp3_ImmediateSamePortRestartServesQuicTrafficRepeated10Times()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var origin = await StartHttp3OriginAsync();
            _output.WriteLine($"HTTP/3 restart endpoints: proxy {_port}, origin {origin.Port}.");
            for (int cycle = 0; cycle < 10; cycle++)
            {
                if (cycle != 0)
                {
                    await _proxy.StartProxyAsync(new WebServiceProxyOptions(CaptureGatewayConfiguration.Direct)
                    {
                        Port = _port,
                        ListenAddress = IPAddress.Loopback,
                        LogFilePath = _logPath,
                        CurrentLogLevel = LogLevel.DEBUG
                    }).WaitAsync(timeout.Token);
                }

                using HttpClient client = CreateNativeClient();
                using HttpRequestMessage request = CreateNativeRequest(origin.Port, path: $"/restart-{cycle}");
                using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(HttpVersion.Version30, response.Version);
                Assert.Equal("HTTP/3", response.Headers.GetValues("X-Origin-Protocol").Single());
                Assert.Equal("native-origin", await response.Content.ReadAsStringAsync(timeout.Token));
                await _proxy.StopProxyAsync().WaitAsync(timeout.Token);
                Assert.Equal(ProxyState.Stopped, _proxy.State);
                Assert.False(_proxy.HasOutstandingResources);
            }

            Assert.Equal(Enumerable.Range(0, 10).Select(cycle => $"/restart-{cycle}"),
                _requests.Select(request => request.Path));
            Assert.Equal(10, _responses.Count);
            Assert.All(_requests, request => Assert.Equal("HTTP/3", request.Version));
            Assert.All(_responses, response => Assert.Equal("HTTP/3", response.Version));
            Assert.Equal(10, origin.Requests.Count);
        }

        [Fact]
        public async Task NativeHttp3_UdpBindFailureRollsBackTheTcpListener()
        {
            await _proxy.StopProxyAsync();
            _port = ProxyTestHarness.GetAvailableProxyPort();
            using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                ExclusiveAddressUse = true
            };
            occupied.Bind(new IPEndPoint(IPAddress.Loopback, _port));
            await Assert.ThrowsAnyAsync<IOException>(() => _proxy.StartProxyAsync(
                new WebServiceProxyOptions(CaptureGatewayConfiguration.Direct)
                {
                    Port = _port,
                    ListenAddress = IPAddress.Loopback,
                    LogFilePath = _logPath,
                    CurrentLogLevel = LogLevel.DEBUG
                }));
            Assert.Equal(ProxyState.Stopped, _proxy.State);
            Assert.False(_proxy.HasOutstandingResources);
            using var tcp = new TcpListener(IPAddress.Loopback, _port);
            tcp.Start();
        }

        [Fact]
        public async Task NativeHttp3_HeadlessRecordingRetainsProtocolAndBodiesForCliAnalysis()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "native.xmatcap");
            await using var origin = await StartHttp3OriginAsync();
            using (var recorder = new ProxyCaptureRecorder(path))
            {
                recorder.Attach(_proxy);
                using HttpClient client = CreateNativeClient();
                using HttpRequestMessage request = CreateNativeRequest(origin.Port, "POST", "/users");
                request.Headers.Add("x-xbl-api-build-version", "adk");
                request.Content = new StringContent("saved-quic-upload");
                using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await _proxy.StopProxyAsync().WaitAsync(timeout.Token);
            }
            using (var saved = new SqLtReadonlyDatabase(path))
            {
                var row = Assert.Single(saved.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords,
                    record => record.Str(WebServiceCaptureMethod.FieldKey_RequestMethod) == "POST");
                Assert.StartsWith("POST /users HTTP/3", row.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders));
                Assert.StartsWith("HTTP/3 200", row.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders));
                Assert.Equal("saved-quic-upload", System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_RequestBody))));
                Assert.Equal("native-origin", System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody))));
            }
            XmatRun analysis = await XmatProcess.RunAsync(directory.Root, "analyze", "native.xmatcap", "--out", "analysis");
            CliAssert.ExitCode(0, analysis);
            Assert.Equal(1, analysis.Json().GetProperty("totals").GetProperty("calls").GetInt32());
        }

        [Fact]
        public async Task NativeHttp3_PopulatesTheLiveGuiCaptureAndRemainsAfterStopping()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var origin = await StartHttp3OriginAsync();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(_certificate);
            using HttpClient client = CreateNativeClient();
            using HttpRequestMessage request = CreateNativeRequest(origin.Port, "POST", "/native-gui", capture.Port);
            request.Content = new StringContent("gui-quic-upload");
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            var row = capture.RowFor("/native-gui");
            Assert.StartsWith("POST /native-gui HTTP/3", row.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders));
            Assert.StartsWith("HTTP/3 200", row.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders));
            Assert.Equal("native-origin", System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody))));
        }

        private static Task<LoopbackOrigin> StartHttp3OriginAsync() => LoopbackOrigin.StartAsync(async context =>
        {
            context.Response.Headers["X-Origin-Protocol"] = context.Request.Protocol;
            await context.Response.WriteAsync("native-origin");
        }, useTls: true, useHttp3: true);

        private static HttpClient CreateNativeClient() => new(new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        });

        private HttpRequestMessage CreateNativeRequest(int originPort, string method = "GET", string path = "/", int? capturePort = null)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), $"https://127.0.0.1:{capturePort ?? _port}{path}")
            {
                Version = HttpVersion.Version30,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            // Route QUIC to XMAT while retaining the real authority and TLS server name.
            request.Headers.Host = $"localhost:{originPort}";
            return request;
        }
    }
}
