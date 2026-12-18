// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XMAT.Operations.Replay;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    // Shared stop deadline, concurrent host shutdown and cleanup-failure handling.
    [Collection(IsolatedProxyTests.Name)]
    public class ProxyShutdownTests
    {
        private const string LogName = "xmat-shutdown-tests.log";

        private sealed class SyncProgress : IProgress<WebProxyStopProgress>
        {
            private readonly List<(WebProxyStopPhase Phase, TimeSpan At)> _reports = new();
            private readonly Stopwatch _clock = Stopwatch.StartNew();

            public void Report(WebProxyStopProgress value)
            {
                lock (_reports)
                {
                    _reports.Add((value.Phase, _clock.Elapsed));
                }
            }

            public TimeSpan FirstReport(WebProxyStopPhase phase)
            {
                lock (_reports)
                {
                    return _reports.First(r => r.Phase == phase).At;
                }
            }
        }

        private static int GetFreePort() => ProxyTestHarness.GetAvailableProxyPort();

        private static WebServiceProxyOptions Options(int port) => new(CaptureGatewayConfiguration.Direct)
        {
            Port = port,
            LogFilePath = LogName,
            CurrentLogLevel = LogLevel.DEBUG
        };

        private static bool CanBindExclusively(int port)
        {
            try
            {
                using var probe = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
                probe.Start();
                probe.Stop();
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        // A request whose capture callback ignores cancellation, so its connection stays open
        // until the stop deadline aborts it. Stop cancels idle and in-flight reads at once, so
        // only work like this reaches the deadline. Returns once the callback is blocked.
        private static async Task<TcpClient> OpenBlockedRequestAsync(
            WebServiceProxy proxy,
            int port,
            ManualResetEventSlim release)
        {
            var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.ReceivedWebRequest += (_, _) =>
            {
                requestSeen.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };

            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var request = Encoding.ASCII.GetBytes("GET http://127.0.0.1:1/ HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
            await client.GetStream().WriteAsync(request);
            await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return client;
        }

        [Fact]
        public async Task Stop_WithStuckConnection_HonoursSharedDeadlineAndAbortsIt()
        {
            int port = GetFreePort();
            var proxy = new WebServiceProxy { StopDeadline = TimeSpan.FromSeconds(1) };
            await proxy.StartProxyAsync(Options(port));
            // Not disposed: the blocked request thread may still be leaving Wait when the test ends.
            var release = new ManualResetEventSlim(false);
            using var stuck = await OpenBlockedRequestAsync(proxy, port, release);

            try
            {
                var clock = Stopwatch.StartNew();
                await proxy.StopProxyAsync();
                clock.Stop();

                Assert.Equal(ProxyState.Stopped, proxy.State);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"stop took {clock.Elapsed}");
                Assert.True(proxy.AbortedConnectionCount >= 1);
                Assert.True(CanBindExclusively(port), "port still held after stop");
            }
            finally
            {
                release.Set();
            }
        }

        [Fact]
        public async Task Stop_StopsBothHostsConcurrently()
        {
            int port = GetFreePort();
            var proxy = new WebServiceProxy { StopDeadline = TimeSpan.FromSeconds(2) };
            await proxy.StartProxyAsync(Options(port));
            // Not disposed: the blocked request thread may still be leaving Wait when the test ends.
            var release = new ManualResetEventSlim(false);
            using var stuck = await OpenBlockedRequestAsync(proxy, port, release);
            var progress = new SyncProgress();

            // The blocked request holds the public host until the deadline, so a sequential
            // stop would report the intercepted phase seconds later.
            try
            {
                await proxy.StopProxyAsync(progress);
            }
            finally
            {
                release.Set();
            }

            var gap = (progress.FirstReport(WebProxyStopPhase.StoppingInterceptedListener) -
                progress.FirstReport(WebProxyStopPhase.StoppingPublicListener)).Duration();
            Assert.True(proxy.AbortedConnectionCount >= 1, "the blocked request did not hold the public host");
            Assert.True(gap < TimeSpan.FromSeconds(1), $"hosts stopped sequentially, gap {gap}");
        }

        [Fact]
        public async Task Stop_WaitsForAdmittedStreamFinalization_AndPublishesTheTransportEndTime()
        {
            byte[] prefix = "data: before stop\n\n"u8.ToArray();
            await using var origin = await LoopbackOrigin.StartAsync(async context =>
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.Body.WriteAsync(prefix, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    // Stopping the proxy intentionally aborts this origin request.
                }
            });
            int port = GetFreePort();
            var proxy = new WebServiceProxy();
            var finalizationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFinalization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalizationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackCount = 0;
            DateTime transportEndedAt = default;
            DateTime callbackStartedAt = default;
            byte[] captured = null;
            proxy.ResponseStreaming = new ResponseStreamingOptions { StreamAllResponses = true };
            proxy.WebResponsePolicyAsync = async (args, cancellationToken) =>
            {
                if (!args.ResponseForwarded)
                    return true;
                Interlocked.Increment(ref callbackCount);
                transportEndedAt = args.Timestamp;
                callbackStartedAt = DateTime.Now;
                captured = args.Response.BodyBytes;
                finalizationStarted.TrySetResult();
                await releaseFinalization.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                finalizationFinished.TrySetResult();
                return true;
            };
            await proxy.StartProxyAsync(Options(port));
            Task stop = null;
            try
            {
                using var handler = new HttpClientHandler
                {
                    Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                    UseProxy = true,
                };
                using var client = new HttpClient(handler);
                using var request = new HttpRequestMessage(HttpMethod.Get, origin.Url("/shutdown"))
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                };
                using HttpResponseMessage response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead);
                Stream body = await response.Content.ReadAsStreamAsync();
                byte[] received = new byte[prefix.Length];
                await body.ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(prefix, received);

                stop = proxy.StopProxyAsync();
                await finalizationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.False(stop.IsCompleted, "stop completed while an admitted finalizer was still running");
                Assert.Equal(prefix, captured);
                Assert.NotEqual(default(DateTime), transportEndedAt);
                Assert.True(
                    transportEndedAt <= callbackStartedAt,
                    $"transport ended at {transportEndedAt:o}, callback started at {callbackStartedAt:o}");
                releaseFinalization.TrySetResult();
                await stop.WaitAsync(TimeSpan.FromSeconds(15));
                await finalizationFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(1, Volatile.Read(ref callbackCount));
                await Task.Delay(200);
                Assert.Equal(1, Volatile.Read(ref callbackCount));
            }
            finally
            {
                releaseFinalization.TrySetResult();
                if (stop != null)
                {
                    await stop.WaitAsync(TimeSpan.FromSeconds(15));
                }
                else if (proxy.State != ProxyState.Stopped)
                {
                    await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(15));
                }
            }
        }

        [Fact]
        public async Task Stop_WithFailingCleanup_StaysFaulted_ThenRetrySucceeds()
        {
            int port = GetFreePort();
            var proxy = new WebServiceProxy();
            await proxy.StartProxyAsync(Options(port));
            proxy.ShutdownFaultInjection = () => throw new InvalidOperationException("injected cleanup failure");

            await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.StopProxyAsync());

            Assert.Equal(ProxyState.Faulted, proxy.State);
            Assert.Contains("injected", proxy.FaultException.Message);

            proxy.ShutdownFaultInjection = null;
            await proxy.StopProxyAsync();
            Assert.Equal(ProxyState.Stopped, proxy.State);
            Assert.Null(proxy.FaultException);
            await proxy.StartProxyAsync(Options(port));
            await proxy.StopProxyAsync();
        }

        // Regression: a cancellation callback that threw escaped before teardown and before the
        // shared stop task was retired, so the hosts kept running and every later stop returned
        // the same failed task.
        [Fact]
        public async Task Stop_WhenCancellationCallbackThrows_StillCleansUpAndRetries()
        {
            int port = GetFreePort();
            var proxy = new WebServiceProxy();
            await proxy.StartProxyAsync(Options(port));
            using var throwing = proxy.RunCancellationToken.Register(
                () => throw new InvalidOperationException("cancellation callback failed"));
            int cleanupFailures = 1;
            proxy.ShutdownFaultInjection = () =>
            {
                if (cleanupFailures-- > 0)
                    throw new InvalidOperationException("injected cleanup failure");
            };

            // The first stop reports the cleanup failure, not the callback's, and still stops both hosts.
            var first = await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.StopProxyAsync());
            Assert.Equal("injected cleanup failure", first.Message);
            Assert.Equal(ProxyState.Faulted, proxy.State);
            Assert.Null(proxy.PublicHost);
            Assert.Null(proxy.InterceptedHost);
            Assert.True(CanBindExclusively(port), "port still held after the first stop");

            // The next stop is a new operation, and it finishes the cleanup.
            await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(ProxyState.Stopped, proxy.State);
            Assert.False(proxy.HasOutstandingResources);

            await proxy.StartProxyAsync(Options(port));
            await proxy.StopProxyAsync();
            Assert.Equal(ProxyState.Stopped, proxy.State);
        }

        // A forwarded stream whose recording hadn't begun when the stop budget ran out is recorded once, within the grace;
        // only its WebResponse policy learns that the finalization was cut short, and the stop succeeds.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Stop_StillRecordsAStreamWhoseFinalizationHadNotBegunWhenTheBudgetRanOut(bool preparing)
        {
            int port = GetFreePort();
            var proxy = new WebServiceProxy { StopDeadline = TimeSpan.FromMilliseconds(300) };
            var recorded = 0;
            var policies = new ConcurrentQueue<bool>();
            proxy.ReceivedWebResponse += (_, args) =>
            {
                if (args.ResponseForwarded)
                    Interlocked.Increment(ref recorded);
            };
            proxy.WebResponsePolicyAsync = (args, cancellationToken) =>
            {
                if (args.ResponseForwarded)
                    policies.Enqueue(cancellationToken.IsCancellationRequested);
                return Task.FromResult(true);
            };
            await proxy.StartProxyAsync(Options(port));
            var request = new ClientRequest
            {
                RequestNumber = 1, Version = "HTTP/1.1", Scheme = "http", Host = "127.0.0.1", Port = 1, Method = "GET",
                Path = "/stream",
            };
            var response = new ServerResponse
            {
                RequestNumber = 1, Version = "HTTP/1.1", Status = "200", StatusDescription = "OK",
                BodyBytes = "data: first\n\n"u8.ToArray(),
            };
            WebServiceProxy.StreamedResponseFinalizer finalizer =
                proxy.RegisterStreamedResponseFinalizer(1001, request, response, processContext: null);
            var cutShort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration =
                finalizer.CancellationToken.Register(() => cutShort.TrySetResult());
            if (preparing)
            {
                finalizer.Complete(DateTime.Now, () => cutShort.Task.Wait(TimeSpan.FromSeconds(30)));
            }
            else
            {
                _ = cutShort.Task.ContinueWith(
                    _ => finalizer.Complete(DateTime.Now, prepareResponse: null),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }

            var clock = Stopwatch.StartNew();
            await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(30));
            clock.Stop();

            Assert.Equal(ProxyState.Stopped, proxy.State);
            Assert.Equal(1, Volatile.Read(ref recorded));
            Assert.Equal(new[] { true }, policies);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"stop took {clock.Elapsed}");
        }

        // The work still counts as its run's while the proxy stays Faulted.
        [Fact]
        public async Task Stop_WithAStreamStillBeingRecordedAfterTheGrace_StaysFaulted_ThenRetrySucceeds()
        {
            int port = GetFreePort();
            var proxy = new WebServiceProxy { StopDeadline = TimeSpan.FromMilliseconds(300) };
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.WebResponsePolicyAsync = async (args, _) =>
            {
                // Ignores its cancellation, as a recording that is stuck would.
                if (args.ResponseForwarded)
                    await release.Task;
                return true;
            };
            await proxy.StartProxyAsync(Options(port));
            try
            {
                var request = new ClientRequest
                {
                    RequestNumber = 1, Version = "HTTP/1.1", Scheme = "http", Host = "127.0.0.1", Port = 1,
                    Method = "GET", Path = "/stream",
                };
                var response = new ServerResponse { RequestNumber = 1, Version = "HTTP/1.1", Status = "200" };
                proxy.RegisterStreamedResponseFinalizer(1001, request, response, processContext: null)
                    .Complete(DateTime.Now, prepareResponse: null);

                var clock = Stopwatch.StartNew();
                TimeoutException failure = await FailingStopAsync(proxy);
                clock.Stop();

                Assert.Equal(ProxyState.Faulted, proxy.State);
                Assert.Same(failure, proxy.FaultException);
                Assert.True(proxy.HasUnfinishedRunWork);
                Assert.True(proxy.HasOutstandingResources);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"stop took {clock.Elapsed}");
                await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.StartProxyAsync(Options(port)));

                release.SetResult();
                await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Equal(ProxyState.Stopped, proxy.State);
                Assert.False(proxy.HasUnfinishedRunWork);
                Assert.False(proxy.HasOutstandingResources);
                await proxy.StartProxyAsync(Options(port));
                await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                release.TrySetResult();
                if (proxy.State != ProxyState.Stopped)
                    await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        // A managed pipeline still running when the budget runs out fails the stop: Faulted, admitting no managed
        // connection and refusing to start; once it ends, a retried stop succeeds and the proxy starts again.
        [Fact]
        public async Task Stop_WithAManagedPipelineHeldPastTheDeadline_StaysFaulted_ThenRetrySucceeds()
        {
            int port = GetFreePort();
            var origin = GateOrigin.Answering();
            var proxy = new WebServiceProxy
            {
                StopDeadline = TimeSpan.FromMilliseconds(500),
                DirectHandlerFactory = origin.Handler,
            };
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.WebRequestPolicyAsync = async (_, _) =>
            {
                // Ignores its cancellation, as work that is stuck in a pipeline would.
                held.TrySetResult();
                await release.Task;
                return true;
            };
            await proxy.StartProxyAsync(Options(port));
            try
            {
                using ManagedReplayClientStream client =
                    proxy.OpenManagedConnection(proxy.RunId, GateCapture.Hop(), ManagedReplayClients.Unresolved);
                await client.WriteAsync(
                    Encoding.ASCII.GetBytes($"GET {GateCapture.OriginUrl}/ HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n"));
                await held.Task.WaitAsync(TimeSpan.FromSeconds(30));

                TimeoutException failure = await FailingStopAsync(proxy);

                Assert.Equal(ProxyState.Faulted, proxy.State);
                Assert.Same(failure, proxy.FaultException);
                Assert.True(proxy.HasUnfinishedRunWork);
                Assert.NotNull(proxy.PublicHost);
                Assert.NotNull(proxy.InterceptedHost);
                Assert.True(proxy.HasOutstandingResources);
                ManagedReplayRouteException refused = Assert.Throws<ManagedReplayRouteException>(
                    () => proxy.OpenManagedConnection(proxy.RunId, GateCapture.Hop(), ManagedReplayClients.Unresolved));
                Assert.Equal(ReplayOperation.ManagedRouteClosedCode, refused.Code);
                await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.StartProxyAsync(Options(port)));

                release.SetResult();
                await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Equal(ProxyState.Stopped, proxy.State);
                Assert.False(proxy.HasUnfinishedRunWork);
                Assert.False(proxy.HasOutstandingResources);
                Assert.True(CanBindExclusively(port), "port still held after the retried stop");
                await proxy.StartProxyAsync(Options(port));
                await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                release.TrySetResult();
                if (proxy.State != ProxyState.Stopped)
                    await proxy.StopProxyAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        // Fails the test, rather than waiting, if the stop doesn't end within 30 seconds.
        private static async Task<TimeoutException> FailingStopAsync(WebServiceProxy proxy)
        {
            Task stopping = proxy.StopProxyAsync();
            if (await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(30))) != stopping)
            {
                Assert.Fail("The stop did not end within 30 seconds.");
            }

            return await Assert.ThrowsAsync<TimeoutException>(() => stopping);
        }
    }
}
