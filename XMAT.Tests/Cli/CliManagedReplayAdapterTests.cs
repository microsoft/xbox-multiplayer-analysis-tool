// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using XMAT.Cli;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Replay;
using XMAT.Tests.Proxy;
using XMAT.Tests.Replay;

namespace XMAT.Tests.Cli
{
    // The parsed adapter acquires a route through the authenticated local broker and sends only through that run.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class CliManagedReplayAdapterTests
    {
        [Fact]
        public async Task ManagedReplayCommandDiscoversAcquiresAndPublishes()
        {
            using var directory = new CliTestDirectory();
            var origin = GateOrigin.Answering("managed");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await using GateBroker broker = GateBroker.ForCapture(capture.Controller);
            Assert.True(capture.Controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route));
            string output = Path.Join(directory.Root, "results");
            CliRequest command = ManagedCompose(route.CaptureId, GateCapture.OriginUrl + "/cli-managed", output);

            CliReport report = await CliReplayCommand.RunAsync(
                command,
                "managed-success",
                configureStorage: false,
                cancellationToken: CancellationToken.None,
                instances: broker.Instances).WaitAsync(GateCapture.Wait);

            Assert.Equal(CliExitCodes.Success, report.ExitCode);
            Assert.Equal(CliCleanupStates.Completed, report.CleanupState);
            Assert.Equal(
                new[] { "summary:summary.json", "replays:replays" },
                report.Artifacts.Select(artifact => artifact.Kind + ":" + artifact.Path));
            Assert.Equal(
                new ManagedReplayRouteInfo(broker.InstanceId, route.CaptureId, route.RunId, route.ProxyUrl),
                report.Replay.ManagedProxyRoute);
            ReplayItemResult item = Assert.Single(report.Replay.Items);
            Assert.Equal(
                (ReplayOutcome.Completed, 200, ReplayTransportOptions.ManagedName, (string)null, (string)null),
                (item.Outcome, item.StatusCode, item.Transport, item.Code, item.ManagedRefusal));
            Assert.True(item.ManagedSendId.HasValue);
            Assert.Equal(1, origin.Requests);
            Assert.Equal(
                new ManagedReplayProvenance(item.ManagedSendId.Value, 0),
                WebProxyCaptureSchema.ReadManagedReplay(capture.RowFor("/cli-managed")));

            string summaryPath = Path.Join(output, CliReplayCommand.SummaryPath);
            Assert.True(File.Exists(summaryPath));
            Assert.EndsWith(
                "managed",
                File.ReadAllText(Path.Join(output, CliReplayCommand.ReplaysPath, "00001", CliReplayCommand.ResponseFile)));
            using (JsonDocument summary = JsonDocument.Parse(File.ReadAllBytes(summaryPath)))
            {
                JsonElement acquired = summary.RootElement.GetProperty("managedProxyRoute");
                Assert.Equal(
                    (broker.InstanceId, route.CaptureId, route.RunId),
                    (acquired.GetProperty("instanceId").GetGuid(), acquired.GetProperty("captureId").GetGuid(),
                        acquired.GetProperty("runId").GetGuid()));
                JsonElement sent = Assert.Single(summary.RootElement.GetProperty("replays").EnumerateArray());
                Assert.Equal(
                    (ReplayTransportOptions.ManagedName, item.ManagedSendId.Value.ToString("N")),
                    (sent.GetProperty("transport").GetString(), sent.GetProperty("managedSendId").GetString()));
            }

            await GateCapture.UntilAsync(() =>
                broker.Server.ActiveStreams == 0 && capture.Proxy.ManagedConnections.ActiveCount == 0);
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            CliAssert.OnlyCurrentUserCanOpen(output);
            CliAssert.NoStagingFolders(directory.Root);
        }

        [Fact]
        public async Task ManagedReplayCommandStopsWithinItsAcquiredRunWithoutFallback()
        {
            using var directory = new CliTestDirectory();
            await using var sentinel = new LoopbackHttpServer(_ => LoopbackResponse.Ok("fallback"));
            var arrived = new TaskCompletionSource<GateArrival>(TaskCreationOptions.RunContinuationsAsynchronously);
            var originDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var origin = new GateOrigin(async (request, cancellationToken) =>
            {
                arrived.TrySetResult(request);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    originDrained.TrySetResult();
                }

                return GateOrigin.Response(System.Net.HttpStatusCode.OK, string.Empty);
            });
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await using GateBroker broker = GateBroker.ForCapture(capture.Controller);
            Assert.True(capture.Controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route));
            string output = Path.Join(directory.Root, "results");
            string target = sentinel.Origin + "/held";
            CliRequest command = ManagedCompose(route.CaptureId, target, output);

            Task<CliReport> running = CliReplayCommand.RunAsync(
                command,
                "managed-stopped",
                configureStorage: false,
                cancellationToken: CancellationToken.None,
                instances: broker.Instances);
            GateArrival dispatched = await arrived.Task.WaitAsync(GateCapture.Wait);
            Assert.Equal(new Uri(target), dispatched.Url);
            Assert.Equal(1, origin.Requests);
            Assert.Equal((0, 0), (sentinel.Connections, sentinel.Requests.Count));

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            CliReport report = await running.WaitAsync(GateCapture.Wait);
            await originDrained.Task.WaitAsync(GateCapture.Wait);
            await GateCapture.UntilAsync(() =>
                broker.Server.ActiveStreams == 0 && capture.Proxy.ManagedConnections.ActiveCount == 0);

            Assert.Equal(CliExitCodes.Cancelled, report.ExitCode);
            Assert.Equal(CliCleanupStates.Completed, report.CleanupState);
            Assert.Equal(
                ReplayOperation.ManagedRouteClosedCode,
                Assert.Single(report.Errors).Code);
            Assert.Equal(
                new ManagedReplayRouteInfo(broker.InstanceId, route.CaptureId, route.RunId, route.ProxyUrl),
                report.Replay.ManagedProxyRoute);
            Assert.Empty(report.Replay.Items);
            Assert.Empty(report.Artifacts);
            Assert.False(Directory.Exists(output));
            Assert.Equal((0, 0), (sentinel.Connections, sentinel.Requests.Count));
            Assert.False(capture.Controller.IsRunning);
            CliAssert.NoStagingFolders(directory.Root);
        }

        private static CliRequest ManagedCompose(Guid captureId, string url, string output)
        {
            CliParseResult parsed = CliCommandLine.Parse(
            [
                "compose",
                "--url", url,
                "--managed-proxy", captureId.ToString("D"),
                "--allow-managed-proxy",
                "--out", output,
            ]);
            Assert.True(parsed.Succeeded, parsed.Error?.Message);
            Assert.Equal(captureId, parsed.Request.Replay.ManagedProxyCaptureId);
            Assert.True(parsed.Request.Replay.AllowManagedProxy);
            return parsed.Request;
        }
    }
}
