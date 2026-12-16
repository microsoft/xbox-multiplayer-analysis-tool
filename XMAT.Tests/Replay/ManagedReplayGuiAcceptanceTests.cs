// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Drawing;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ManagedReplayGuiAcceptanceTests
    {
        [Fact]
        public async Task ToolbarServiceStop_CancelsAndDrainsTheOwnedGuiManagedReplayBeforeTakingItsLease()
        {
            var origin = GateOrigin.Holding();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await RunOwnedStopAsync(
                capture,
                GateCapture.Captured(1, "/held"),
                waitForPause: false,
                arrived: () => origin.Requests == 1);
            Assert.Equal(1, origin.Requests);
        }

        [Fact]
        public async Task ToolbarServiceStop_WhileManagedReplayIsBreakpointPaused_CompletesWithoutDeadlock()
        {
            var origin = GateOrigin.Answering();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await AcceptanceCapture.StartPausingAsync(
                certificate,
                origin.Handler,
                GateCapture.OriginUrl + "/paused",
                BreakpointStage.Request);
            await RunOwnedStopAsync(capture, GateCapture.Captured(1, "/paused"), waitForPause: true);
            Assert.Equal(0, origin.Requests);
        }

        [Fact]
        public async Task OwnerStop_CancelledMenuReplayReportsCountsAndInFlightWarning()
        {
            var origin = GateOrigin.Holding();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            Dispatcher dispatcher = Application.Current.Dispatcher;
            (CaptureAppModel model, TestContext context, ReplayRecordingTarget target) =
                await CreateModelAsync(dispatcher, capture.Controller);
            Assert.True(capture.Controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor descriptor));
            var selection = new ManagedReplayRouteSelection(
                descriptor.CaptureId,
                descriptor.RunId,
                "Live capture",
                descriptor.ProxyUrl);
            var messages = new List<string>();
            var provider = new ControllerRouteProvider(capture.Controller, selection);
            var view = await dispatcher.InvokeAsync(() => new CaptureConnectionView
            {
                IsReplayPreparationCurrent = () => true,
                ManagedReplayRoutes = provider,
                ReplayTarget = target,
                ConfirmReplay = _ => true,
                ShowReplayMessage = (message, _) => messages.Add(message),
            });

            Task<ReplayRunResult> running = await dispatcher.InvokeAsync(() =>
                view.ReissueFromMenuAsync(new ReissueRequest(
                    new[] { GateCapture.Captured(1, "/owner-stop") },
                    ManagedRoute: selection)));
            await GateCapture.UntilAsync(() => origin.Requests == 1);
            CaptureOperationResult stopped = await model.CaptureOperations.SetRunningAsync(context, false)
                .WaitAsync(LiveProxyCapture.StopBudget);
            ReplayRunResult run = await running.WaitAsync(GateCapture.Wait);

            Assert.True(stopped.Succeeded);
            Assert.Equal(OperationOutcome.Cancelled, run.Result.Outcome);
            Assert.True(run.CancelledByOwner);
            Assert.StartsWith(
                Localization.GetLocalizedString(
                    "REPLAY_CANCELLED_BY_OWNER",
                    run.Recorded,
                    1,
                    run.Destination),
                Assert.Single(messages),
                StringComparison.Ordinal);
            await RemoveModelAsync(dispatcher, model);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OwnerStop_ComposerShowsOwnerReasonUnlessUserCancellationCameFirst(bool userFirst)
        {
            var origin = GateOrigin.Holding();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            Dispatcher dispatcher = Application.Current.Dispatcher;
            (CaptureAppModel model, TestContext context, ReplayRecordingTarget target) =
                await CreateModelAsync(dispatcher, capture.Controller);
            Assert.True(capture.Controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor descriptor));
            var selection = new ManagedReplayRouteSelection(
                descriptor.CaptureId,
                descriptor.RunId,
                "Live capture",
                descriptor.ProxyUrl);
            var provider = new ControllerRouteProvider(capture.Controller, selection);
            int recorded = -1;
            RequestComposerWindow window = await dispatcher.InvokeAsync(() =>
            {
                var composer = RequestComposerWindow.ForNewRequest(
                    confirm: _ => true,
                    recording: target,
                    managedReplayRoutes: provider);
                composer.RunEnded = recorder => recorded = recorder.Recorded;
                Find<TextBox>(composer, "UrlBox").Text = GateCapture.OriginUrl + "/composer-owner-stop";
                Find<ChoiceCard>(composer, "ManagedRouteCard").IsChecked = true;
                ComboBox routes = Find<ComboBox>(composer, "ManagedRouteBox");
                routes.SelectedItem = routes.Items.Cast<ComboBoxItem>().Single(item => item.IsEnabled);
                return composer;
            });
            try
            {
                Task sending = await dispatcher.InvokeAsync(() => window.SendAsync());
                await GateCapture.UntilAsync(() => origin.Requests == 1);
                Task<CaptureOperationResult> stopping = await dispatcher.InvokeAsync(() =>
                {
                    if (userFirst)
                    {
                        window.CancelSend();
                        Assert.True(model.CanCancelOwnedManagedReplay(context));
                    }
                    return model.CaptureOperations.SetRunningAsync(context, false);
                });

                Assert.True((await stopping.WaitAsync(LiveProxyCapture.StopBudget)).Succeeded);
                await sending.WaitAsync(GateCapture.Wait);
                Assert.True(recorded >= 0);
                string status = await dispatcher.InvokeAsync(() =>
                    Find<TextBlock>(window, "StatusText").Text);
                if (userFirst)
                {
                    Assert.StartsWith(
                        "Cancelled.",
                        status,
                        StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        Localization.GetLocalizedString(
                            "REPLAY_CANCELLED_BY_OWNER",
                            recorded,
                            1,
                            CaptureAppModel.ReplayContextName),
                        status,
                        StringComparison.Ordinal);
                }
                else
                {
                    Assert.StartsWith(
                        ManagedReplayUi.OwnerCancellationText(
                            recorded,
                            planned: 1,
                            destination: CaptureAppModel.ReplayContextName),
                        status,
                        StringComparison.Ordinal);
                }
            }
            finally
            {
                await dispatcher.InvokeAsync(() => window.Close());
                await RemoveModelAsync(dispatcher, model);
            }
        }

        [Fact]
        public async Task SameCaptureRepeatTwo_FreezesSelectionAndCorrelatesLogicalAndPhysicalRowsOnce()
        {
            string[] paths = ["/same-one", "/same-two"];
            var origin = GateOrigin.Answering("original");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            using (HttpClient device = capture.CreateClient())
            {
                foreach (string path in paths)
                {
                    Assert.Equal(
                        "original",
                        await device.GetStringAsync(GateCapture.OriginUrl + path).WaitAsync(GateCapture.Wait));
                }
            }

            IDataRecord[] originals = paths.Select(path => capture.RowFor(path)).ToArray();
            Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> before =
                originals.ToDictionary(row => row.RowId, AcceptanceCapture.Stored);
            ProxyConnectionModel[] frozen = originals.Select(row => new ProxyConnectionModel(row)).ToArray();
            Dispatcher dispatcher = Application.Current.Dispatcher;
            var setup = await CreateModelAsync(dispatcher, capture.Controller);
            CaptureAppModel model = setup.Model;
            ReplayRecordingTarget target = setup.Target;
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            var selection = new ManagedReplayRouteSelection(
                lease.CaptureId,
                lease.RunId,
                "Live capture",
                lease.Proxy.ToString());
            using var acquisition = new ManagedReplayRouteAcquisition(selection, lease);
            ReplaySnapshot snapshot = ReplaySnapshot.Of(
                new ReissueRequest(frozen, Repeat: 2, ManagedRoute: selection),
                "Live capture");
            OperationResult<ReplayMenuPlan> preview =
                await CaptureConnectionView.PreviewReplayMenuAsync(snapshot, acquisition);
            Assert.True(preview.Succeeded, preview.Diagnostics.FirstOrDefault()?.Code);
            preview.Value.Confirm();

            Task<ReplayRunResult> running = await dispatcher.InvokeAsync(
                () => CaptureConnectionView.ReissueAsync(preview.Value, target));
            ReplayRunResult run = await running.WaitAsync(GateCapture.Wait);

            Assert.True(run.Result.Succeeded, run.Result.Diagnostics.FirstOrDefault()?.Code);
            Assert.Equal(4, run.Result.Value.Items.Count);
            ProxyConnectionModel[] logical = await dispatcher.InvokeAsync(() =>
                ((WebServiceDeviceCaptureController)model.GetOrAddReplayContext().CaptureController)
                .ProxyConnections
                .ToArray());
            Assert.Equal(4, logical.Length);
            await GateCapture.UntilAsync(() =>
                paths.Sum(path => capture.RowsFor(path).Count) == originals.Length + 4);
            IDataRecord[] physical = paths
                .SelectMany(path => capture.RowsFor(path))
                .Where(row => !before.ContainsKey(row.RowId))
                .ToArray();
            Assert.Equal(4, physical.Length);
            foreach (IDataRecord original in originals)
            {
                Assert.Equal(before[original.RowId], AcceptanceCapture.Stored(original));
            }

            Guid[] logicalSends = logical
                .Select(row => Assert.NotNull(row.ManagedReplayRoute.ManagedSendId))
                .Order()
                .ToArray();
            (Guid Send, int Hop)[] physicalHops = physical
                .Select(row => WebProxyCaptureSchema.ReadManagedReplay(row).Value)
                .Select(provenance => (provenance.SendId, provenance.Hop))
                .OrderBy(item => item.SendId)
                .ToArray();
            Assert.Equal(4, logicalSends.Distinct().Count());
            Assert.All(physicalHops, hop => Assert.Equal(0, hop.Hop));
            Assert.Equal(logicalSends, physicalHops.Select(hop => hop.Send).ToArray());
            Assert.Equal(
                new[] { 0, 0, 1, 1 },
                run.Result.Value.Items.Select(item => Assert.NotNull(item.SourceIndex)).Order().ToArray());
            Assert.Equal((4, 4), (logical.Length, physical.Length));
            Assert.Equal(6, origin.Requests);
            await RemoveModelAsync(dispatcher, model);
        }

        private static async Task RunOwnedStopAsync(
            LiveProxyCapture capture,
            ProxyConnectionModel source,
            bool waitForPause,
            Func<bool> arrived = null)
        {
            Dispatcher dispatcher = Application.Current.Dispatcher;
            (CaptureAppModel model, TestContext context, ReplayRecordingTarget target) =
                await CreateModelAsync(dispatcher, capture.Controller);
            ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            var selection = new ManagedReplayRouteSelection(
                lease.CaptureId,
                lease.RunId,
                "Live capture",
                lease.Proxy.ToString());
            using var acquisition = new ManagedReplayRouteAcquisition(selection, lease);
            ReplaySnapshot snapshot = ReplaySnapshot.Of(
                new ReissueRequest(new[] { source }, ManagedRoute: selection),
                "Live capture");
            OperationResult<ReplayMenuPlan> preview =
                await CaptureConnectionView.PreviewReplayMenuAsync(snapshot, acquisition);
            Assert.True(preview.Succeeded, preview.Diagnostics.FirstOrDefault()?.Code);
            preview.Value.Confirm();

            Task<ReplayRunResult> running = await dispatcher.InvokeAsync(
                () => CaptureConnectionView.ReissueAsync(preview.Value, target));
            if (waitForPause)
            {
                await AcceptanceCapture.PausesAsync(capture, view => view.Pending.Count == 1);
            }
            else
            {
                await GateCapture.UntilAsync(arrived ??
                    (() => capture.Proxy.ManagedConnections.ActiveCount == 1));
            }

            CaptureOperationResult stopped = await model.CaptureOperations.SetRunningAsync(context, false)
                .WaitAsync(LiveProxyCapture.StopBudget);
            ReplayRunResult run = await running.WaitAsync(GateCapture.Wait);

            Assert.True(stopped.Succeeded);
            Assert.False(stopped.IsRunning);
            Assert.Equal(OperationOutcome.Cancelled, run.Result.Outcome);
            Assert.Equal("replay.cancelled", Assert.Single(run.Result.Diagnostics).Code);
            Assert.False(model.IsCaptureDataOperationRunning);
            Assert.Equal(0, capture.Proxy.ManagedConnections.ActiveCount);
            await RemoveModelAsync(dispatcher, model);
        }

        private static async Task<(CaptureAppModel Model, TestContext Context, ReplayRecordingTarget Target)> CreateModelAsync(
            Dispatcher dispatcher,
            WebServiceDeviceCaptureController controller) =>
            await dispatcher.InvokeAsync(() =>
            {
                var appModel = new CaptureAppModel(dispatcher);
                var captureContext = new TestContext(controller);
                appModel.CaptureDeviceContexts.Add(captureContext);
                var recording = new ReplayRecordingTarget(
                    appModel,
                    action => dispatcher.Invoke(action),
                    tableOf: _ => null);
                return (appModel, captureContext, recording);
            });

        private static Task RemoveModelAsync(Dispatcher dispatcher, CaptureAppModel model) =>
            dispatcher.InvokeAsync(async () =>
            {
                foreach (ICaptureDeviceContext tab in model.CaptureDeviceContexts.ToArray())
                {
                    tab.IsReadOnly = true;
                    await model.RemoveDeviceContextAsync(tab);
                }
            }).Task.Unwrap();

        private static T Find<T>(Window window, string name) where T : class =>
            Assert.IsType<T>(window.FindName(name));

        private sealed class ControllerRouteProvider(
            WebServiceDeviceCaptureController controller,
            ManagedReplayRouteSelection selection) : IManagedReplayRouteProvider
        {
            public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes() =>
            [
                new(
                    selection.CaptureId,
                    selection.RunId,
                    selection.DisplayName,
                    selection.Endpoint,
                    ManagedReplayRouteAvailability.Available),
            ];

            public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection requested)
            {
                if (requested.CaptureId != selection.CaptureId ||
                    requested.RunId != selection.RunId)
                {
                    return null;
                }
                ManagedReplayRouteLease lease = controller.AcquireManagedReplayRoute();
                return lease == null ? null : new ManagedReplayRouteAcquisition(selection, lease);
            }
        }

        private sealed class TestContext(
            WebServiceDeviceCaptureController controller) : ICaptureDeviceContext
        {
            public DeviceType DeviceType => DeviceType.GenericProxyDevice;
            public CaptureType CaptureType => CaptureType.WebProxy;
            public string DeviceName => controller.DeviceName;
            public bool IsSelected { get; set; }
            public bool IsReadOnly { get; set; }
            public Color DeviceColor { get; set; }
            public IDeviceCaptureController CaptureController => controller;
        }
    }
}
