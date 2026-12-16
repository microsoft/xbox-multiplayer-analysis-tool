// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ReplayMenuManagedRouteTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public ReplayMenuManagedRouteTests(CaptureUiApplicationFixture application) => _application = application;

        static ReplayMenuManagedRouteTests() => Localization.LoadLanguage("en-us");

        [Fact]
        public void Menu_KeepsDirectItemsAndAddsRouteFirstDestinationsWithEveryVariantAndEmptyState()
        {
            _application.Run(window =>
            {
                ProxyConnectionModel row = Capture(1, "/one");
                CaptureConnectionView view = HostListUiTests.CaptureView(new HostListPolicy(), row);
                var provider = new MenuProvider();
                view.ManagedReplayRoutes = provider;
                HostListUiTests.ShowCaptureView(window, view);
                DataGrid grid = (DataGrid)view.FindName("ConnectionList");
                DataGridRow gridRow = HostListUiTests.Row(grid, row);
                ContextMenu menu = HostListUiTests.Open(gridRow);

                MenuItem replay = Assert.Single(
                    menu.Items.OfType<MenuItem>(),
                    item => Equals(item.Header, Words("REPLAY_MENU")));
                MenuItem through = Assert.Single(
                    replay.Items.OfType<MenuItem>(),
                    item => Equals(item.Header, Words("REPLAY_THROUGH_CAPTURE")));
                MenuItem destination = Assert.Single(
                    through.Items.OfType<MenuItem>(),
                    item => item.IsEnabled && item.HasItems);
                ReissueRequest[] managed = Flatten(destination)
                    .Where(item => item.Command == WebServiceProxyCommands.Reissue)
                    .Select(item => Assert.IsType<ReissueRequest>(item.CommandParameter))
                    .ToArray();
                Assert.Equal(8, managed.Length);
                Assert.All(managed, request => Assert.Equal(provider.Available.ToSelection(), request.ManagedRoute));
                Assert.Contains(through.Items.OfType<MenuItem>(), item => !item.IsEnabled &&
                    ((string)item.Header).Contains("Transitioning", StringComparison.Ordinal));
                Assert.Equal(8, Flatten(replay).Count(item =>
                    item.Command == WebServiceProxyCommands.Reissue &&
                    ((ReissueRequest)item.CommandParameter).ManagedRoute == null));
                menu.IsOpen = false;

                provider.Empty = true;
                ContextMenu emptyMenu = HostListUiTests.Open(gridRow);
                MenuItem emptyReplay = Assert.Single(
                    emptyMenu.Items.OfType<MenuItem>(),
                    item => Equals(item.Header, Words("REPLAY_MENU")));
                MenuItem emptyThrough = Assert.Single(
                    emptyReplay.Items.OfType<MenuItem>(),
                    item => Equals(item.Header, Words("REPLAY_THROUGH_CAPTURE")));
                Assert.Contains(
                    emptyThrough.Items.OfType<MenuItem>(),
                    item => !item.IsEnabled && Equals(item.Header, Words("REPLAY_NO_ELIGIBLE_CAPTURE")));
                emptyMenu.IsOpen = false;
            });
        }

        [Fact]
        public Task ManagedPlan_UsesSharedPreviewForCountsAndRefusesAnInvalidBatchBeforeConsent() =>
            _application.RunAsync(async () =>
            {
                ManagedReplayRouteState state = GateBroker.Route((_, _, _) =>
                    ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(
                        "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray())));
                ManagedReplayRouteSelection selection = Selection(state);
                using var acquisition = new ManagedReplayRouteAcquisition(selection, state.Acquire());
                ProxyConnectionModel post = Capture(1, "/post", "POST");
                ProxyConnectionModel get = Capture(2, "/get");
                ReplaySnapshot snapshot = ReplaySnapshot.Of(
                    new ReissueRequest(
                        new[] { post, get },
                        Repeat: 2,
                        Unconditional: true,
                        Verify: true,
                        ManagedRoute: selection),
                    "Source");

                OperationResult<ReplayMenuPlan> preview =
                    await CaptureConnectionView.PreviewReplayMenuAsync(snapshot, acquisition)
                        .WaitAsync(GateCapture.Wait);

                Assert.True(preview.Succeeded, preview.Diagnostics.FirstOrDefault()?.Code);
                ReplayMenuPlan plan = preview.Value;
                Assert.Equal((4L, 2L, 0L, true), (plan.Sends, plan.UnsafeSends, plan.OriginChangeSends, plan.UsesManagedProxy));
                Assert.All(plan.Previews, item => Assert.True(item.UsesManagedProxy));
                Assert.Contains(
                    RequestComposerWindow.ManagedRouteLabel(selection),
                    CaptureConnectionView.ConfirmationMessage(plan),
                    StringComparison.Ordinal);

                ProxyConnectionModel invalid = new(
                    3, "200", DateTime.UtcNow, TimeSpan.Zero, "http", "example.test", "GET", "/outside",
                    "GET /outside HTTP/1.1\r\nHost: example.test\r\n", [], "HTTP/1.1 200 OK\r\n", [], "127.0.0.1");
                ReplaySnapshot invalidSnapshot = ReplaySnapshot.Of(
                    new ReissueRequest(new[] { invalid }, ManagedRoute: selection),
                    "Source");
                OperationResult<ReplayMenuPlan> refused =
                    await CaptureConnectionView.PreviewReplayMenuAsync(invalidSnapshot, acquisition)
                        .WaitAsync(GateCapture.Wait);

                Assert.Equal(OperationOutcome.InvalidInput, refused.Outcome);
                Assert.Equal(ReplayOperation.ManagedRouteScopeCode, Assert.Single(refused.Diagnostics).Code);
                state.Invalidate();
            });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task ReissueThroughCapture_SafeBatch_AsksOnce_AndDecliningSendsNothing(bool accept) =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var questions = new List<string>();
                var view = MenuView(model, provider, questions, accept);

                ReplayRunResult run = await view.ReissueFromMenuAsync(new ReissueRequest(
                    new[] { Capture(1, "/safe") },
                    ManagedRoute: provider.Choice.ToSelection())).WaitAsync(GateCapture.Wait);

                Assert.Single(questions);
                if (!accept)
                {
                    Assert.Null(run);
                    Assert.Equal(0, provider.Opens);
                    Assert.Empty(model.CaptureDeviceContexts);
                }
                else
                {
                    Assert.NotNull(run);
                    Assert.True(run.Result.Succeeded, run.Result.Diagnostics.FirstOrDefault()?.Code);
                    Assert.Equal(1, provider.Opens);
                    Assert.Single(((WebServiceDeviceCaptureController)model.GetOrAddReplayContext()
                        .CaptureController).ProxyConnections);
                    await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                }
            });

        [Fact]
        public Task DirectExecutionOfAnUnconfirmedManagedPlan_IsRefusedBeforeRecordingOrOpeningAStream() =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                using ManagedReplayRouteAcquisition acquisition =
                    provider.TryAcquire(provider.Choice.ToSelection());
                ReplaySnapshot snapshot = ReplaySnapshot.Of(
                    new ReissueRequest(
                        new[] { Capture(1, "/unconfirmed") },
                        ManagedRoute: provider.Choice.ToSelection()),
                    "Source");
                OperationResult<ReplayMenuPlan> preview =
                    await CaptureConnectionView.PreviewReplayMenuAsync(snapshot, acquisition)
                        .WaitAsync(GateCapture.Wait);
                Assert.True(preview.Succeeded, preview.Diagnostics.FirstOrDefault()?.Code);
                Assert.False(preview.Value.Confirmed);
                Assert.Throws<ArgumentException>(() => new ReplayMenuPlan(
                    snapshot,
                    provider.Choice.ToSelection() with { RunId = Guid.NewGuid() },
                    preview.Value.Previews,
                    preview.Value.Prepared));
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);

                ReplayRunResult run = await CaptureConnectionView.ReissueAsync(
                    preview.Value,
                    new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null)).WaitAsync(GateCapture.Wait);

                Assert.Equal(OperationOutcome.InvalidInput, run.Result.Outcome);
                OperationDiagnostic diagnostic = Assert.Single(run.Result.Diagnostics);
                Assert.Equal(ReplayOperation.ManagedRoutePolicyCode, diagnostic.Code);
                Assert.Equal(ReplayOperation.ManagedRoutePolicyMessage, diagnostic.Message);
                Assert.Equal(0, provider.Opens);
                Assert.Empty(model.CaptureDeviceContexts);
            });

        [Fact]
        public Task ManagedPlan_RequiresAnAcquisitionForTheExactRequestedRun() =>
            _application.RunAsync(async () =>
            {
                Guid captureId = Guid.NewGuid();
                var requested = new ManagedReplayRouteSelection(
                    captureId,
                    Guid.NewGuid(),
                    "Requested run",
                    "http://127.0.0.1:8080");
                ReplaySnapshot snapshot = ReplaySnapshot.Of(
                    new ReissueRequest(
                        new[] { Capture(1, "/requested") },
                        ManagedRoute: requested),
                    "Source");

                await Assert.ThrowsAsync<ArgumentException>(
                    () => CaptureConnectionView.PreviewReplayMenuAsync(snapshot, acquisition: null))
                    .WaitAsync(GateCapture.Wait);

                Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
                var acquiredState = new ManagedReplayRouteState(
                    captureId,
                    Guid.NewGuid(),
                    proxy,
                    (_, _, _) => throw new InvalidOperationException("The invariant opens no stream."));
                var acquired = new ManagedReplayRouteSelection(
                    acquiredState.CaptureId,
                    acquiredState.RunId,
                    "Another run",
                    acquiredState.Proxy.ToString());
                using var acquisition = new ManagedReplayRouteAcquisition(acquired, acquiredState.Acquire());
                try
                {
                    await Assert.ThrowsAsync<ArgumentException>(
                        () => CaptureConnectionView.PreviewReplayMenuAsync(snapshot, acquisition))
                        .WaitAsync(GateCapture.Wait);
                }
                finally
                {
                    acquiredState.Invalidate();
                }
            });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task ReissueThroughCapture_WhenTheRunCannotBeAcquired_SaysUnavailableAndSendsNothing(bool stale) =>
            _application.RunAsync(async () =>
            {
                var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
                try
                {
                    IManagedReplayRouteProvider provider;
                    ManagedReplayRouteSelection selection;
                    IDisposable providerLifetime = null;
                    if (stale)
                    {
                        var current = new ExecutingProvider();
                        providerLifetime = current;
                        provider = current;
                        selection = current.Choice.ToSelection() with { RunId = Guid.NewGuid() };
                    }
                    else
                    {
                        var unavailable = new MenuProvider();
                        provider = unavailable;
                        selection = unavailable.Available.ToSelection();
                    }

                    using (providerLifetime)
                    {
                        var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                        var messages = new List<string>();
                        var questions = new List<string>();
                        var view = MenuView(
                            model,
                            provider,
                            questions,
                            accept: false,
                            messages: messages);

                        ReplayRunResult run = await view.ReissueFromMenuAsync(new ReissueRequest(
                            new[] { Capture(1, "/unavailable", port: server.Port) },
                            ManagedRoute: selection)).WaitAsync(GateCapture.Wait);

                        Assert.Null(run);
                        Assert.Equal(
                            Words("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                            Assert.Single(messages));
                        Assert.Empty(questions);
                        Assert.Empty(server.Requests);
                        Assert.Empty(model.CaptureDeviceContexts);
                    }
                }
                finally
                {
                    await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                }
            });

        [Fact]
        public Task RouteEndingDuringConfirmation_SaysUnavailable_AndCreatesNoReplayRows() =>
            _application.RunAsync(async () =>
            {
                var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
                try
                {
                    using var provider = new ExecutingProvider();
                    var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                    var messages = new List<string>();
                    var view = MenuView(
                        model,
                        provider,
                        questions: null,
                        accept: true,
                        messages: messages);
                    int confirmations = 0;
                    view.ConfirmReplay = _ =>
                    {
                        confirmations++;
                        provider.Invalidate();
                        return true;
                    };

                    ReplayRunResult run = await view.ReissueFromMenuAsync(new ReissueRequest(
                        new[] { Capture(1, "/confirmation", port: server.Port) },
                        ManagedRoute: provider.Choice.ToSelection())).WaitAsync(GateCapture.Wait);

                    Assert.Null(run);
                    Assert.Equal(1, confirmations);
                    Assert.Equal(Words("REPLAY_MANAGED_ROUTE_UNAVAILABLE"), Assert.Single(messages));
                    Assert.Equal(0, provider.Opens);
                    Assert.Empty(server.Requests);
                    Assert.Empty(model.CaptureDeviceContexts);
                }
                finally
                {
                    await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                }
            });

        [Fact]
        public Task RouteEndingDuringExecution_SaysUnavailable_NotCancellationOrFallback() =>
            _application.RunAsync(async () =>
            {
                var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
                try
                {
                    var stream = new RouteEndingStream();
                    using var provider = new ExecutingProvider(
                        opener: (_, _, _) => ValueTask.FromResult<ManagedReplayStream>(stream));
                    var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                    var messages = new List<string>();
                    var view = MenuView(
                        model,
                        provider,
                        questions: null,
                        accept: true,
                        messages: messages);

                    Task<ReplayRunResult> running = view.ReissueFromMenuAsync(new ReissueRequest(
                        new[] { Capture(1, "/execution", port: server.Port) },
                        ManagedRoute: provider.Choice.ToSelection()));
                    await stream.RequestWritten.WaitAsync(GateCapture.Wait);
                    provider.Invalidate();
                    Assert.True(stream.Aborted);
                    ReplayRunResult run = await running.WaitAsync(GateCapture.Wait);

                    Assert.Equal(OperationOutcome.Cancelled, run.Result.Outcome);
                    Assert.Equal(
                        ReplayOperation.ManagedRouteClosedCode,
                        Assert.Single(run.Result.Diagnostics).Code);
                    Assert.Equal(Words("REPLAY_MANAGED_ROUTE_UNAVAILABLE"), Assert.Single(messages));
                    Assert.Equal(1, provider.Opens);
                    Assert.Empty(server.Requests);
                    await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                }
                finally
                {
                    await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                }
            });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task CancelOrUnloadBehindPreviewBarrier_AsksNothingAndSendsNothing(bool unload) =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var questions = new List<string>();
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool current = true;
                var view = MenuView(model, provider, questions, accept: true);
                view.IsReplayPreparationCurrent = () => current;
                view.PrepareReplayMenu = async (snapshot, acquisition, token) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token).WaitAsync(GateCapture.Wait);
                    return await CaptureConnectionView.PreviewReplayMenuAsync(
                        snapshot,
                        acquisition,
                        cancellationToken: token).WaitAsync(GateCapture.Wait);
                };

                Task<ReplayRunResult> preparing = view.ReissueFromMenuAsync(new ReissueRequest(
                    new[] { Capture(1, "/barrier") },
                    ManagedRoute: provider.Choice.ToSelection()));
                await entered.Task.WaitAsync(GateCapture.Wait);
                if (unload)
                {
                    current = false;
                    view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                }
                else
                {
                    view.CancelReissue();
                }
                release.TrySetResult();

                Assert.Null(await preparing.WaitAsync(GateCapture.Wait));
                Assert.Empty(questions);
                Assert.Equal(0, provider.Opens);
                Assert.Empty(model.CaptureDeviceContexts);
            });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task ClosingOrShutdownBehindPreviewBarrier_AsksNothingAndSendsNothing(bool shutdown) =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var questions = new List<string>();
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var view = MenuView(model, provider, questions, accept: true);
                view.PrepareReplayMenu = async (snapshot, acquisition, token) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token).WaitAsync(GateCapture.Wait);
                    return await CaptureConnectionView.PreviewReplayMenuAsync(
                        snapshot,
                        acquisition,
                        cancellationToken: token).WaitAsync(GateCapture.Wait);
                };

                Task<ReplayRunResult> preparing = null;
                try
                {
                    preparing = view.ReissueFromMenuAsync(new ReissueRequest(
                        new[] { Capture(1, "/lifecycle") },
                        ManagedRoute: provider.Choice.ToSelection()));
                    await entered.Task.WaitAsync(GateCapture.Wait);
                    if (shutdown)
                    {
                        model.BeginShutdown();
                    }
                    else
                    {
                        Assert.True(await model.CanCloseAsync().WaitAsync(GateCapture.Wait));
                    }
                    release.TrySetResult();

                    Assert.Null(await preparing.WaitAsync(GateCapture.Wait));
                    Assert.Empty(questions);
                    Assert.Equal(0, provider.Opens);
                    Assert.Empty(model.CaptureDeviceContexts);
                }
                finally
                {
                    release.TrySetResult();
                    if (preparing is { IsCompleted: false })
                    {
                        view.CancelReissue();
                    }
                    if (!shutdown && model.IsClosing)
                    {
                        model.CancelClosePreparation();
                    }
                }
            });

        [Fact]
        public Task CancellationDuringConfirmation_WinsEvenWhenTheAnswerIsYes() =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var questions = new List<string>();
                var view = MenuView(model, provider, questions, accept: true);
                view.ConfirmReplay = message =>
                {
                    questions.Add(message);
                    view.CancelReissue();
                    return true;
                };

                ReplayRunResult run = await view.ReissueFromMenuAsync(new ReissueRequest(
                    new[] { Capture(1, "/cancel-confirmation") },
                    ManagedRoute: provider.Choice.ToSelection())).WaitAsync(GateCapture.Wait);

                Assert.Null(run);
                Assert.Single(questions);
                Assert.Equal(0, provider.Opens);
                Assert.Empty(model.CaptureDeviceContexts);
            });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task HostedPreparation_StopsWhenItsSourceUnloadsOrChangesDataContext(bool replaceDataContext) =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var questions = new List<string>();
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var sourceController = new WebServiceDeviceCaptureController(
                    "Source",
                    DeviceType.GenericProxyDevice,
                    false,
                    new ProxyPortPool());
                var source = new TestCaptureDeviceContext(sourceController);
                var view = MenuView(model, provider, questions, accept: true);
                view.IsReplayPreparationCurrent = null;
                view.DataContext = source;
                view.PrepareReplayMenu = async (snapshot, acquisition, token) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token).WaitAsync(GateCapture.Wait);
                    return await CaptureConnectionView.PreviewReplayMenuAsync(
                        snapshot,
                        acquisition,
                        cancellationToken: token).WaitAsync(GateCapture.Wait);
                };
                var host = new Window
                {
                    Content = view,
                    Left = -12000,
                    Top = -12000,
                    Width = 900,
                    Height = 700,
                    ShowInTaskbar = false,
                };
                try
                {
                    host.Show();
                    WpfTestHost.Pump();
                    Assert.True(view.IsLoaded);
                    Task<ReplayRunResult> preparing = view.ReissueFromMenuAsync(new ReissueRequest(
                        new[] { Capture(1, "/hosted") },
                        ManagedRoute: provider.Choice.ToSelection()));
                    await entered.Task.WaitAsync(GateCapture.Wait);
                    if (replaceDataContext)
                    {
                        view.DataContext = new TestCaptureDeviceContext(new WebServiceDeviceCaptureController(
                            "Replacement",
                            DeviceType.GenericProxyDevice,
                            false,
                            new ProxyPortPool()));
                        Assert.True(view.IsLoaded);
                    }
                    else
                    {
                        host.Content = null;
                        WpfTestHost.Pump();
                        Assert.False(view.IsLoaded);
                    }
                    release.TrySetResult();

                    Assert.Null(await preparing.WaitAsync(GateCapture.Wait));
                    Assert.Empty(questions);
                    Assert.Equal(0, provider.Opens);
                    Assert.Empty(model.CaptureDeviceContexts);
                }
                finally
                {
                    release.TrySetResult();
                    host.Close();
                }
            });

        [Fact]
        public Task CancelReplayFromAnotherView_CancelsPreparation_WhileItsUnloadDoesNot() =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var source = MenuView(model, provider, questions: null, accept: true);
                var other = new CaptureConnectionView();
                CancellationToken preparationToken = default;
                source.PrepareReplayMenu = async (snapshot, acquisition, token) =>
                {
                    preparationToken = token;
                    entered.TrySetResult();
                    try
                    {
                        await release.Task.WaitAsync(token).WaitAsync(GateCapture.Wait);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        cancelled.TrySetResult();
                        throw;
                    }
                    return await CaptureConnectionView.PreviewReplayMenuAsync(
                        snapshot,
                        acquisition,
                        cancellationToken: token).WaitAsync(GateCapture.Wait);
                };

                Task<ReplayRunResult> preparing = null;
                try
                {
                    preparing = source.ReissueFromMenuAsync(new ReissueRequest(
                        new[] { Capture(1, "/other-view") },
                        ManagedRoute: provider.Choice.ToSelection()));
                    await entered.Task.WaitAsync(GateCapture.Wait);
                    other.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                    Assert.False(preparationToken.IsCancellationRequested);
                    Assert.False(preparing.IsCompleted);

                    other.CancelReissue();
                    Assert.True(preparationToken.IsCancellationRequested);
                    await cancelled.Task.WaitAsync(GateCapture.Wait);

                    Assert.Null(await preparing.WaitAsync(GateCapture.Wait));
                    Assert.Equal(0, provider.Opens);
                    Assert.Empty(model.CaptureDeviceContexts);
                }
                finally
                {
                    release.TrySetResult();
                    if (preparing is { IsCompleted: false })
                    {
                        source.CancelReissue();
                    }
                }
            });

        [Fact]
        public Task AcceptedPreparationHandsOffToExecutionBeforeTheSourceViewUnloads() =>
            _application.RunAsync(async () =>
            {
                CaptureConnectionView view = null;
                using var provider = new ExecutingProvider(opener: (_, _, _) =>
                {
                    view.Dispatcher.Invoke(() =>
                        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)));
                    return ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(
                        "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray()));
                });
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                view = MenuView(model, provider, questions: null, accept: true);

                ReplayRunResult run = await view.ReissueFromMenuAsync(new ReissueRequest(
                    new[] { Capture(1, "/handoff") },
                    ManagedRoute: provider.Choice.ToSelection())).WaitAsync(GateCapture.Wait);

                Assert.NotNull(run);
                Assert.True(run.Result.Succeeded, run.Result.Diagnostics.FirstOrDefault()?.Code);
                Assert.Equal(1, provider.Opens);
                Assert.Single(((WebServiceDeviceCaptureController)model.GetOrAddReplayContext()
                    .CaptureController).ProxyConnections);
                await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
            });

        [Fact]
        public Task ManagedMenuExecution_UsesOneCountedConsentForTheFrozenRepeatVerifyAndUnconditionalBatch() =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var view = new CaptureConnectionView
                {
                    IsReplayPreparationCurrent = () => true,
                    ManagedReplayRoutes = provider,
                    ReplayTarget = new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null),
                    ShowReplayMessage = (_, _) => { },
                };
                int confirmations = 0;
                string question = null;
                view.ConfirmReplay = message =>
                {
                    confirmations++;
                    question = message;
                    return true;
                };
                ProxyConnectionModel post = Capture(1, "/post", "POST");
                ProxyConnectionModel get = Capture(2, "/get");
                get.Replay = ReplayProvenance.Composed;
                var previousDestination = new ManagedReplayRouteProvenance(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    "Previous capture",
                    "http://127.0.0.1:8090",
                    Guid.NewGuid(),
                    null);
                get.ManagedReplayRoute = previousDestination;
                string[] originalHeads = [post.RequestLineAndHeaders, get.RequestLineAndHeaders];
                var request = new ReissueRequest(
                    new[] { post, get },
                    Repeat: 2,
                    Unconditional: true,
                    Verify: true,
                    ManagedRoute: provider.Choice.ToSelection());

                ReplayRunResult run =
                    await view.ReissueFromMenuAsync(request).WaitAsync(GateCapture.Wait);

                Assert.NotNull(run);
                Assert.True(run.Result.Succeeded, run.Result.Diagnostics.FirstOrDefault()?.Code);
                Assert.Equal((1, 4, 4), (confirmations, provider.Opens, run.Result.Value.Items.Count));
                Assert.Contains("4", question, StringComparison.Ordinal);
                Assert.Contains(
                    RequestComposerWindow.ManagedRouteLabel(provider.Choice.ToSelection()),
                    question,
                    StringComparison.Ordinal);
                Assert.Equal(originalHeads, new[] { post.RequestLineAndHeaders, get.RequestLineAndHeaders });
                Assert.Equal(previousDestination, get.ManagedReplayRoute);
                ProxyConnectionModel[] recorded =
                    ((WebServiceDeviceCaptureController)model.GetOrAddReplayContext().CaptureController)
                    .ProxyConnections
                    .ToArray();
                Assert.Equal(4, recorded.Length);
                Assert.All(recorded, row =>
                {
                    Assert.Equal(ReplaySourceKind.Reissued, row.Replay.Kind);
                    Assert.Equal(provider.Choice.CaptureId, row.ManagedReplayRoute.CaptureId);
                });
                await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
            });

        [Fact]
        public void SavingAndReopening_KeepsPhysicalHopIds_ButNotTheLogicalDestinationLink()
        {
            using var database = new SqLtDatabase();
            database.Initialize();
            IDataTable table = database.CreateTable(
                WebServiceCaptureMethod.TableName,
                WebProxyCaptureSchema.CreateFields());
            Guid send = Guid.NewGuid();
            ProxyConnectionModel physical = Capture(1, "/physical");
            physical.SetManagedReplay(new ManagedReplayProvenance(send, 0));
            ProxyConnectionModel logical = Capture(2, "/logical");
            logical.ManagedReplayRoute = new ManagedReplayRouteProvenance(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "Local test",
                "http://127.0.0.1:8080",
                send,
                null);
            physical.AddToDataTable("Capture", table);
            logical.AddToDataTable(CaptureAppModel.ReplayContextName, table);

            ProxyConnectionModel[] reopened = table.Dataset.DataRecords
                .OrderBy(record => record.RowId)
                .Select(record => new ProxyConnectionModel(record))
                .ToArray();

            Assert.Equal(new ManagedReplayProvenance(send, 0), reopened[0].ManagedReplay);
            Assert.Null(reopened[0].ManagedReplayRoute);
            Assert.Null(reopened[1].ManagedReplayRoute);
            Assert.Null(reopened[1].ManagedReplay);
        }

        [Fact]
        public void ManagedRefusalWording_UsesTypedCodes_UnknownFallback_AndNeverAPlain403()
        {
            ReplayItemResult Item(string code, string refusal, int status = 0) => new(
                1,
                null,
                null,
                1,
                code == null ? ReplayOutcome.Completed : ReplayOutcome.Failed,
                status,
                TimeSpan.Zero,
                0,
                0,
                code,
                null,
                Transport: ReplayTransportOptions.ManagedName,
                ManagedRefusal: refusal);

            Assert.Equal(
                Words("REPLAY_NOTE_MANAGED_REFUSAL_CHANGED"),
                ReplayRecorder.ManagedRefusalNote(Item(ReplayOperation.ManagedRouteRefusedCode, "changed")));
            Assert.Equal(
                Words("REPLAY_NOTE_MANAGED_REFUSAL_UNKNOWN"),
                ReplayRecorder.ManagedRefusalNote(Item(ReplayOperation.ManagedRouteRefusedCode, "future")));
            Assert.Null(ReplayRecorder.ManagedRefusalNote(Item(code: null, refusal: null, status: 403)));

            ManagedReplayRouteState state = GateBroker.Route((_, _, _) =>
                throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode));
            using ManagedReplayRouteLease lease = state.Acquire();
            var plan = new ReplayPlanPreview(
                new RequestReplayDraft { Url = "http://127.0.0.1:8081/" },
                null,
                1,
                false,
                false,
                new ReplayTransportOptions(ReplayHttpVersion.Http11, ManagedRoute: lease));
            Assert.Equal(
                Words("COMPOSER_MANAGED_ROUTE_UNAVAILABLE"),
                RequestComposerWindow.RunRefusalText(
                    new OperationDiagnostic(
                        ReplayOperation.ManagedRouteClosedCode,
                        OperationDiagnosticSeverity.Error,
                        "The route ended."),
                    plan));
            Assert.DoesNotContain(
                Words("COMPOSER_MANAGED_ROUTE_UNAVAILABLE"),
                RequestComposerWindow.RunRefusalText(
                    new OperationDiagnostic(
                        "replay.cancelled",
                        OperationDiagnosticSeverity.Info,
                        "Replay was cancelled."),
                    plan),
                StringComparison.Ordinal);
            state.Invalidate();
        }

        [Fact]
        public void ClosedMenuPreparationWithoutItems_UsesUnavailableWording_WhileCancellationStaysCancellation()
        {
            OperationDiagnostic closed = Diagnostic(
                ReplayOperation.ManagedRouteClosedCode,
                "The route ended.");
            OperationDiagnostic cancelled = Diagnostic(
                "replay.cancelled",
                "Replay was cancelled.");
            Assert.Equal(
                Words("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                CaptureConnectionView.ReplayPlanFailureText(
                    OperationResult<ReplayMenuPlan>.Failure(OperationOutcome.Cancelled, closed)));
            Assert.DoesNotContain(
                Words("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                CaptureConnectionView.ReplayPlanFailureText(
                    OperationResult<ReplayMenuPlan>.Failure(OperationOutcome.Cancelled, cancelled)),
                StringComparison.Ordinal);
        }

        [Fact]
        public void ManagedBusyWording_ExplainsTheCapacityWaitAndThatTheRequestWasNotSent()
        {
            const string Expected =
                "The selected capture had no free managed replay connection after XMAT waited about one second. " +
                "This request was not sent. No direct fallback was used.";
            Assert.Equal(Expected, Words("COMPOSER_MANAGED_ROUTE_BUSY"));
            Assert.Equal(Expected, Words("REPLAY_MANAGED_ROUTE_BUSY"));
            Assert.Equal(
                Expected,
                RequestComposerWindow.ManagedFailureText(ReplayOperation.ManagedRouteBusyCode, refusal: null));
            var item = new ReplayItemResult(
                1,
                null,
                null,
                1,
                ReplayOutcome.Failed,
                0,
                TimeSpan.Zero,
                0,
                0,
                ReplayOperation.ManagedRouteBusyCode,
                null,
                Transport: ReplayTransportOptions.ManagedName);
            Assert.Equal(Expected, CaptureConnectionView.ManagedReplayFailureText(item));
            ReplayItemResult redirected = item with { Redirects = 1 };
            const string Redirected =
                "Redirect hop 1 was not sent because the selected capture had no free managed replay connection after " +
                "the bounded wait. Earlier hops may already have reached the server. No direct fallback was used.";
            Assert.Equal(Redirected, CaptureConnectionView.ManagedReplayFailureText(redirected));
            Assert.Equal(
                Redirected,
                RequestComposerWindow.ManagedFailureText(
                    ReplayOperation.ManagedRouteBusyCode,
                    refusal: null,
                    redirects: 1));
        }

        [Fact]
        public void OwnerCancellationWording_IsExact()
        {
            Assert.Equal(
                "Replay cancelled to allow the requested stop or change of its destination capture. " +
                    "2 of 5 planned sends were recorded in the XMAT Replays tab. An in-flight request may already have " +
                    "reached the server and may be unrecorded. No direct fallback was used.",
                ManagedReplayUi.OwnerCancellationText(2, 5, CaptureAppModel.ReplayContextName));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task ManagedBusyOutcome_KeepsTheBatchSummaryAndTypedExplanation(bool verify) =>
            _application.RunAsync(async () =>
            {
                using var provider = new ExecutingProvider(busy: true);
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var messages = new List<string>();
                var view = new CaptureConnectionView
                {
                    IsReplayPreparationCurrent = () => true,
                    ManagedReplayRoutes = provider,
                    ReplayTarget = new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null),
                    ConfirmReplay = _ => true,
                    ShowReplayMessage = (message, _) => messages.Add(message),
                };
                var request = new ReissueRequest(
                    new[] { Capture(1, "/busy") },
                    Verify: verify,
                    ManagedRoute: provider.Choice.ToSelection());

                ReplayRunResult run =
                    await view.ReissueFromMenuAsync(request).WaitAsync(GateCapture.Wait);

                Assert.NotNull(run);
                Assert.True(run.Result.Succeeded, run.Result.Diagnostics.FirstOrDefault()?.Code);
                Assert.Equal(ReplayOperation.ManagedRouteBusyCode, Assert.Single(run.Result.Value.Items).Code);
                string message = Assert.Single(messages);
                Assert.Contains(Words("REPLAY_MANAGED_ROUTE_BUSY"), message, StringComparison.Ordinal);
                Assert.Contains(
                    verify
                        ? "Replayed 1 requests:"
                        : Words("REPLAY_SOME_FAILED", 1, 1, CaptureAppModel.ReplayContextName),
                    message,
                    StringComparison.Ordinal);
                await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
            });

        [Fact]
        public Task CloseDuringMenuReplay_DefersOutcomeUntilAnAbortedCloseResumes() =>
            _application.RunAsync(async () =>
            {
                (CaptureAppModel model, List<string> messages, Task<bool> closing, Task<ReplayRunResult> running,
                    LoopbackHttpServer server, CaptureConnectionView view) =
                    await StartClosingReplayAsync(owner: null).WaitAsync(GateCapture.Wait);
                try
                {
                    Assert.True(await closing.WaitAsync(GateCapture.Wait));
                    ReplayRunResult run = await running.WaitAsync(GateCapture.Wait);
                    Assert.Equal(OperationOutcome.Cancelled, run.Result.Outcome);
                    Assert.Empty(messages);

                    model.CancelClosePreparation();
                    await GateCapture.UntilAsync(() => messages.Count == 1).WaitAsync(GateCapture.Wait);

                    Assert.Equal(
                        Words(
                            "REPLAY_CANCELLED_OTHER",
                            run.Recorded,
                            1,
                            run.Destination),
                        Assert.Single(messages));
                    GC.KeepAlive(view);
                }
                finally
                {
                    await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                    await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                }
            });

        [Fact]
        public Task CloseDuringMenuReplay_DiscardsOutcomeOnShutdown() =>
            _application.RunAsync(async () =>
            {
                (CaptureAppModel model, List<string> messages, Task<bool> closing, Task<ReplayRunResult> running,
                    LoopbackHttpServer server, CaptureConnectionView view) =
                    await StartClosingReplayAsync(owner: null).WaitAsync(GateCapture.Wait);
                try
                {
                    Assert.True(await closing.WaitAsync(GateCapture.Wait));
                    Assert.Equal(
                        OperationOutcome.Cancelled,
                        (await running.WaitAsync(GateCapture.Wait)).Result.Outcome);
                    Assert.Empty(messages);

                    model.BeginShutdown();
                    await Dispatcher.CurrentDispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle).Task.WaitAsync(GateCapture.Wait);

                    Assert.Empty(messages);
                    GC.KeepAlive(view);
                }
                finally
                {
                    await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                    await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                }
            });

        [Fact]
        public Task CloseDuringMenuReplay_DiscardsOutcomeWhenItsOwnerCloses() =>
            _application.RunAsync(async () =>
            {
                var owner = new Window
                {
                    Left = -12000,
                    Top = -12000,
                    Width = 900,
                    Height = 700,
                    ShowInTaskbar = false,
                };
                owner.Show();
                CaptureAppModel model = null;
                List<string> messages = null;
                Task<bool> closing = null;
                Task<ReplayRunResult> running = null;
                LoopbackHttpServer server = null;
                CaptureConnectionView view = null;
                try
                {
                    (model, messages, closing, running, server, view) =
                        await StartClosingReplayAsync(owner).WaitAsync(GateCapture.Wait);
                    Assert.True(await closing.WaitAsync(GateCapture.Wait));
                    Assert.Equal(
                        OperationOutcome.Cancelled,
                        (await running.WaitAsync(GateCapture.Wait)).Result.Outcome);
                    Assert.Empty(messages);

                    owner.Close();
                    model.CancelClosePreparation();
                    await Dispatcher.CurrentDispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle).Task.WaitAsync(GateCapture.Wait);

                    Assert.Empty(messages);
                    GC.KeepAlive(view);
                }
                finally
                {
                    if (owner.IsVisible)
                    {
                        owner.Close();
                    }
                    if (server != null)
                    {
                        await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                    }
                    if (model != null)
                    {
                        await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                    }
                }
            });

        [Fact]
        public void MenuPresenter_UserCancellationWinsOverOwner_AndGenericCancellationKeepsWarnings()
        {
            _application.Run(_ =>
            {
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var messages = new List<string>();
                var view = new CaptureConnectionView
                {
                    ReplayTarget = new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null),
                    ShowReplayMessage = (message, _) => messages.Add(message),
                };
                var cancelled = OperationResult<ReplayResult>.Failure(
                    OperationOutcome.Cancelled,
                    Diagnostic("replay.cancelled", "Replay was cancelled."));
                var both = new ReplayRunResult(
                    cancelled,
                    Destination: CaptureAppModel.ReplayContextName,
                    Recorded: 1,
                    NotRecorded: 1,
                    CancelledByUser: true,
                    CancelledByOwner: true);

                view.ShowReplayOutcome(
                    owner: null,
                    plannedSends: 3,
                    verify: false,
                    managed: true,
                    run: both);

                string user = Assert.Single(messages);
                Assert.StartsWith(
                    Words("REPLAY_CANCELLED", 1, 3, CaptureAppModel.ReplayContextName),
                    user,
                    StringComparison.Ordinal);
                Assert.DoesNotContain(Words("REPLAY_CANCELLED_BY_OWNER", 1, 3, CaptureAppModel.ReplayContextName), user);
                Assert.Contains(Words("REPLAY_NOT_RECORDED", 1, CaptureAppModel.ReplayContextName), user);

                messages.Clear();
                var generic = both with
                {
                    CancelledByUser = false,
                    CancelledByOwner = false,
                    OmittedBodies = 1,
                    BodyBudgetBytes = 1024 * 1024,
                };
                view.ShowReplayOutcome(
                    owner: null,
                    plannedSends: 3,
                    verify: false,
                    managed: true,
                    run: generic);

                string neutral = Assert.Single(messages);
                Assert.StartsWith(
                    "Replay cancelled: 1 of 3 planned sends were recorded in the XMAT Replays tab. " +
                        "An in-flight request may already have reached the server and may be unrecorded.",
                    neutral,
                    StringComparison.Ordinal);
                Assert.Contains(Words("REPLAY_BODIES_NOT_KEPT", 1, CaptureAppModel.ReplayContextName, 1L), neutral);
                Assert.Contains(Words("REPLAY_NOT_RECORDED", 1, CaptureAppModel.ReplayContextName), neutral);
            });
        }

        [Fact]
        public void MenuPresenter_MapsTheManagedPolicyDiagnostic()
        {
            _application.Run(_ =>
            {
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var messages = new List<string>();
                var view = new CaptureConnectionView
                {
                    ReplayTarget = new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null),
                    ShowReplayMessage = (message, _) => messages.Add(message),
                };
                var run = new ReplayRunResult(OperationResult<ReplayResult>.Failure(
                    OperationOutcome.InvalidInput,
                    new OperationDiagnostic(
                        ReplayOperation.ManagedRoutePolicyCode,
                        OperationDiagnosticSeverity.Error,
                        ReplayOperation.ManagedRoutePolicyMessage)));

                view.ShowReplayOutcome(
                    owner: null,
                    plannedSends: 1,
                    verify: false,
                    managed: true,
                    run: run);

                Assert.Equal(Words("REPLAY_MANAGED_ROUTE_POLICY"), Assert.Single(messages));
            });
        }

        private static async Task<(
            CaptureAppModel Model,
            List<string> Messages,
            Task<bool> Closing,
            Task<ReplayRunResult> Running,
            LoopbackHttpServer Server,
            CaptureConnectionView View)> StartClosingReplayAsync(Window owner)
        {
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new LoopbackHttpServer(_ =>
            {
                arrived.TrySetResult();
                return new LoopbackResponse(Hang: true);
            });
            try
            {
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var messages = new List<string>();
                var view = new CaptureConnectionView
                {
                    IsReplayPreparationCurrent = () => true,
                    ReplayTarget = new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null),
                    ShowReplayMessage = (message, _) => messages.Add(message),
                };
                if (owner != null)
                {
                    owner.Content = view;
                    WpfTestHost.Pump();
                }

                Task<ReplayRunResult> running = view.ReissueFromMenuAsync(new ReissueRequest(
                    new[] { Capture(1, "/closing", port: server.Port) }));
                await arrived.Task.WaitAsync(GateCapture.Wait);
                Task<bool> closing = model.CanCloseAsync();
                return (model, messages, closing, running, server, view);
            }
            catch
            {
                await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                throw;
            }
        }

        private static OperationDiagnostic Diagnostic(string code, string message) =>
            new(code, OperationDiagnosticSeverity.Info, message);

        private static IEnumerable<MenuItem> Flatten(ItemsControl parent)
        {
            foreach (object child in parent.Items)
            {
                if (child is not MenuItem item)
                    continue;
                yield return item;
                foreach (MenuItem nested in Flatten(item))
                    yield return nested;
            }
        }

        private static ManagedReplayRouteSelection Selection(ManagedReplayRouteState state) =>
            new(state.CaptureId, state.RunId, "Local test", state.Proxy.ToString());

        private static ProxyConnectionModel Capture(
            long number,
            string path,
            string method = "GET",
            int port = 8081) =>
            new(
                number,
                "200",
                DateTime.UtcNow,
                TimeSpan.Zero,
                "http",
                $"127.0.0.1:{port}",
                method,
                path,
                $"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n",
                [],
                "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n",
                [],
                "127.0.0.1");

        private static string Words(string key, params object[] args) =>
            Localization.GetLocalizedString(key, args);

        private static CaptureConnectionView MenuView(
            CaptureAppModel model,
            IManagedReplayRouteProvider provider,
            List<string> questions,
            bool accept,
            List<string> messages = null)
        {
            var view = new CaptureConnectionView
            {
                IsReplayPreparationCurrent = () => true,
                ManagedReplayRoutes = provider,
                ReplayTarget = new ReplayRecordingTarget(
                    model,
                    action => Dispatcher.CurrentDispatcher.Invoke(action),
                    tableOf: _ => null),
                ConfirmReplay = message =>
                {
                    questions?.Add(message);
                    return accept;
                },
                ShowReplayMessage = (message, _) => messages?.Add(message),
            };
            return view;
        }

        private static async Task RemoveAllAsync(CaptureAppModel model)
        {
            foreach (ICaptureDeviceContext context in model.CaptureDeviceContexts.ToArray())
            {
                await model.RemoveDeviceContextAsync(context).WaitAsync(GateCapture.Wait);
            }
        }

        private sealed class TestCaptureDeviceContext(
            IDeviceCaptureController captureController) : ICaptureDeviceContext
        {
            public DeviceType DeviceType => DeviceType.GenericProxyDevice;

            public CaptureType CaptureType => CaptureType.WebProxy;

            public string DeviceName => "Test source";

            public bool IsSelected { get; set; }

            public bool IsReadOnly { get; set; }

            public System.Drawing.Color DeviceColor { get; set; }

            public IDeviceCaptureController CaptureController { get; } = captureController;
        }

        private sealed class MenuProvider : IManagedReplayRouteProvider
        {
            internal MenuProvider()
            {
                Available = new ManagedReplayRouteChoice(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    "Local test",
                    "http://127.0.0.1:8080",
                    ManagedReplayRouteAvailability.Available);
            }

            internal ManagedReplayRouteChoice Available { get; }
            internal bool Empty { get; set; }

            public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes() => Empty
                ? Array.Empty<ManagedReplayRouteChoice>()
                :
                [
                    Available,
                    new(
                        Guid.NewGuid(),
                        null,
                        "Transitioning",
                        null,
                        ManagedReplayRouteAvailability.IneligibleListener),
                ];

            public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection) => null;
        }

        private sealed class ExecutingProvider : IManagedReplayRouteProvider, IDisposable
        {
            private readonly ManagedReplayRouteState _state;

            internal ExecutingProvider(bool busy = false, ManagedReplayOpener opener = null)
            {
                _state = GateBroker.Route((hop, client, cancellationToken) =>
                {
                    Opens++;
                    if (busy)
                    {
                        throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteBusyCode);
                    }
                    if (opener != null)
                    {
                        return opener(hop, client, cancellationToken);
                    }
                    return ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(
                        "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray()));
                });
                Choice = new ManagedReplayRouteChoice(
                    _state.CaptureId,
                    _state.RunId,
                    "Local test",
                    _state.Proxy.ToString(),
                    ManagedReplayRouteAvailability.Available);
            }

            internal ManagedReplayRouteChoice Choice { get; }

            internal int Opens { get; private set; }

            public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes() => [Choice];

            public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection) =>
                selection == Choice.ToSelection() && _state.IsCurrent
                    ? new ManagedReplayRouteAcquisition(selection, _state.Acquire())
                    : null;

            internal void Invalidate() => _state.Invalidate();

            public void Dispose() => _state.Invalidate();
        }

        private sealed class RouteEndingStream : GateStream
        {
            private readonly TaskCompletionSource _ended =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _written =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task RequestWritten => _written.Task;

            public override ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                if (!buffer.IsEmpty)
                {
                    _written.TrySetResult();
                }
                return base.WriteAsync(buffer, cancellationToken);
            }

            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                await _ended.Task.WaitAsync(cancellationToken).WaitAsync(GateCapture.Wait);
                throw new IOException("The managed replay route ended.");
            }

            internal override void Abort()
            {
                base.Abort();
                _ended.TrySetResult();
            }

            protected override int Next(Span<byte> buffer) => 0;
        }
    }
}
