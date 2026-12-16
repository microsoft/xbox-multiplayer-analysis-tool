// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Http;
using XMAT.Operations.Export;
using XMAT.SharedInterfaces;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XMAT.Tests.Proxy.ResponseStreamingTests;

namespace XMAT.Tests.Proxy
{
    // Stopping a capture while a streamed response is still open completes that response's capture with what arrived
    // (XMAT-012): its row keeps the forwarded prefix and the time the stream ended, its WebResponse script still runs on
    // a copy, and the session exports as complete.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class StreamedResponseShutdownCaptureTests
    {
        [Theory]
        [InlineData("http11")]
        [InlineData("https11")]
        [InlineData("https2")]
        public async Task StoppingTheCapture_CompletesAnOpenStreamedResponse(string route)
        {
            (Version version, bool tls) = Route(route);
            await using var origin = await LoopbackOrigin.StartAsync(EventsUntilAborted, useTls: tls);
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate);
            await capture.EnableResponseScriptAsync(
                "if (Params.Request.Method != \"CONNECT\") { Params.Response.Status = \"599\"; }");
            using HttpClient client = capture.CreateClient();
            DateTime sent = DateTime.Now;
            using var request = NewRequest(HttpMethod.Get, origin.Url("/events"), version);

            (HttpResponseMessage response, string first) = await ReadFirstBytesAsync(client, request, "data: first");
            using (response)
            {
                Assert.True(first.Contains("data: first", StringComparison.Ordinal),
                    $"{route}: the event stream did not reach the client");
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            }
            DateTime stopped = DateTime.Now;

            IDataRecord record = capture.RowFor("/events");
            var row = new ProxyConnectionModel(record);
            Assert.Equal("data: first\n\n", Encoding.ASCII.GetString(row.ResponseBody ?? Array.Empty<byte>()));
            Assert.True(row.HasRecordedResponseTimestamp, $"{route}: the open stream's capture was not completed");
            Assert.InRange(
                DateTime.Parse(record.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp)),
                sent,
                stopped);
            Assert.Equal("200", row.Status);
            Assert.Contains(capture.Warnings, warning => warning.Contains("/events", StringComparison.Ordinal));
            using ICaptureExportSnapshot snapshot = capture.Controller.CreateExportSnapshot("d1");
            Assert.True(
                snapshot.Sessions.Single(session => session.Path.EndsWith("/events", StringComparison.Ordinal)).IsComplete,
                $"{route}: the stopped stream's session is not complete for export");
        }

        // The stop ends within its budget and grace, far within the script's own deadline, and the row keeps the forwarded
        // body and end time, recorded before the script ran.
        [Fact]
        public async Task StoppingTheCapture_CutsAHeldResponseScriptShort_AndKeepsTheStreamRecorded()
        {
            await using var origin = await LoopbackOrigin.StartAsync(OneEvent);
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            using var entered = new ScriptSignal();
            using var release = new ScriptSignal();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate);
            try
            {
                capture.Proxy.StopDeadline = TimeSpan.FromSeconds(1);
                capture.Controller.CaptureCallbackDrainTimeoutOverride = TimeSpan.FromSeconds(30);
                await capture.EnableResponseScriptAsync(
                    "if (Params.Request.Method != \"CONNECT\") { " +
                    $"{entered.Open}.Set(); {release.Open}.WaitOne(30000); }}");
                using HttpClient client = capture.CreateClient();
                using (HttpResponseMessage response = await client.GetAsync(origin.Url("/events")))
                {
                    Assert.Equal("data: first\n\n", await response.Content.ReadAsStringAsync());
                }
                Assert.True(await entered.WaitAsync(), "the WebResponse script never ran");

                var clock = Stopwatch.StartNew();
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                clock.Stop();

                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"the stop took {clock.Elapsed}");
                Assert.False(capture.Controller.IsRunning);
                Assert.Equal(ProxyState.Stopped, capture.Proxy.State);
                var row = new ProxyConnectionModel(capture.RowFor("/events"));
                Assert.Equal("data: first\n\n", Encoding.ASCII.GetString(row.ResponseBody ?? Array.Empty<byte>()));
                Assert.True(row.HasRecordedResponseTimestamp, "the stream's capture was not completed");
            }
            finally
            {
                release.Set();
            }
        }

        // The capture stays open meanwhile, so the finalization still records its row once when it ends.
        [Fact]
        public async Task AStopThatAFinalizationOutlasts_Fails_KeepsTheCaptureOpen_AndARetryEndsIt()
        {
            await using var origin = await LoopbackOrigin.StartAsync(OneEvent);
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await LiveProxyCapture.StartAsync(certificate);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int finalizations = 0;
            Func<HttpResponseEventArgs, CancellationToken, Task<bool>> record = capture.Proxy.WebResponsePolicyAsync;
            capture.Proxy.WebResponsePolicyAsync = async (args, cancellationToken) =>
            {
                if (!args.ResponseForwarded)
                    return await record(args, cancellationToken);

                // Ignores its cancellation, as a finalization that is stuck would.
                Interlocked.Increment(ref finalizations);
                held.TrySetResult();
                await release.Task;
                bool accepted = await record(args, cancellationToken);
                recorded.TrySetResult();
                return accepted;
            };
            try
            {
                capture.Proxy.StopDeadline = TimeSpan.FromMilliseconds(500);
                capture.Controller.CaptureCallbackDrainTimeoutOverride = TimeSpan.FromSeconds(30);
                using HttpClient client = capture.CreateClient();
                using (HttpResponseMessage response = await client.GetAsync(origin.Url("/events")))
                {
                    Assert.Equal("data: first\n\n", await response.Content.ReadAsStringAsync());
                }
                await held.Task.WaitAsync(LiveProxyCapture.StopBudget);

                var clock = Stopwatch.StartNew();
                await Assert.ThrowsAsync<TimeoutException>(
                    () => capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget));
                clock.Stop();

                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"the stop took {clock.Elapsed}");
                Assert.Equal(ProxyState.Faulted, capture.Proxy.State);
                Assert.True(capture.Controller.IsRunning, "the failed stop closed the capture");
                Assert.False(
                    new ProxyConnectionModel(capture.RowFor("/events")).HasRecordedResponseTimestamp,
                    "the stream was recorded before its finalization ended");

                release.SetResult();
                await recorded.Task.WaitAsync(LiveProxyCapture.StopBudget);
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

                Assert.False(capture.Controller.IsRunning);
                Assert.Equal(ProxyState.Stopped, capture.Proxy.State);
                Assert.Equal(1, Volatile.Read(ref finalizations));
                var row = new ProxyConnectionModel(capture.RowFor("/events"));
                Assert.Equal("data: first\n\n", Encoding.ASCII.GetString(row.ResponseBody ?? Array.Empty<byte>()));
                Assert.True(row.HasRecordedResponseTimestamp, "the stream's capture was not completed");
            }
            finally
            {
                release.TrySetResult();
            }
        }

        private static async Task OneEvent(HttpContext context)
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: first\n\n");
        }

        // An event stream that sends one event, then stays open until its request is aborted.
        private static async Task EventsUntilAborted(HttpContext context)
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: first\n\n");
            await context.Response.Body.FlushAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The proxy shutdown aborts the event-stream request.
            }
        }
    }
}
