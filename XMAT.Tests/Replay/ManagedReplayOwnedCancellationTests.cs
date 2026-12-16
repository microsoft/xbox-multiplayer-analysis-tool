// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Drawing;
using System.Windows.Threading;
using XMAT.ApplicationServices;
using XMAT.Models;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Replay
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ManagedReplayOwnedCancellationTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public ManagedReplayOwnedCancellationTests(CaptureUiApplicationFixture application) => _application = application;

        [Fact]
        public Task Stop_AfterRouteLoss_CancelsAndDrainsTheExactRecordingBeforeTakingItsLease() =>
            _application.RunAsync(async () =>
            {
                Setup setup = Create();
                var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                IDisposable recording = null;
                using CancellationTokenRegistration registration = setup.Cancellation.Token.Register(() =>
                {
                    cancellationStarted.TrySetResult();
                    _ = ReleaseAsync();
                });
                async Task ReleaseAsync()
                {
                    await release.Task.WaitAsync(GateCapture.Wait);
                    recording.Dispose();
                }

                Assert.True(setup.Model.TryBeginCancellableCaptureDataOperation(
                    setup.Cancellation,
                    setup.Route,
                    out recording));
                Assert.False(setup.Model.CanStopCaptures);
                Assert.True(setup.Model.CanStopCapture(setup.Context));
                Task<CaptureOperationResult> stopping = setup.Operations.SetRunningAsync(setup.Context, false);
                await cancellationStarted.Task.WaitAsync(GateCapture.Wait);

                Assert.False(stopping.IsCompleted);
                Assert.True(setup.Model.IsCaptureDataOperationCancelledByOwner(recording));
                Assert.Equal(0, setup.Adapter.StopCount);
                release.SetResult();

                CaptureOperationResult result = await stopping.WaitAsync(GateCapture.Wait);
                Assert.True(result.Succeeded);
                Assert.False(setup.Controller.IsRunning);
                Assert.Equal(1, setup.Adapter.StopCount);
                Assert.False(setup.Model.IsCaptureDataOperationRunning);
                setup.Cancellation.Dispose();
            });

        [Fact]
        public Task Close_AfterRouteLoss_CancelsAndDrainsTheExactRecording() =>
            _application.RunAsync(async () =>
            {
                Setup setup = Create();
                var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                IDisposable recording = null;
                using CancellationTokenRegistration registration = setup.Cancellation.Token.Register(() =>
                {
                    cancellationStarted.TrySetResult();
                    _ = ReleaseAsync();
                });
                async Task ReleaseAsync()
                {
                    await release.Task.WaitAsync(GateCapture.Wait);
                    recording.Dispose();
                }

                Assert.True(setup.Model.TryBeginCancellableCaptureDataOperation(
                    setup.Cancellation,
                    setup.Route,
                    out recording));
                Task<bool> closing = setup.Model.CanCloseAsync();
                await cancellationStarted.Task.WaitAsync(GateCapture.Wait);

                Assert.False(closing.IsCompleted);
                Assert.False(setup.Model.IsCaptureDataOperationCancelledByOwner(recording));
                release.SetResult();

                Assert.True(await closing.WaitAsync(GateCapture.Wait));
                Assert.False(setup.Model.IsCaptureDataOperationRunning);
                setup.Model.CancelClosePreparation();
                setup.Cancellation.Dispose();
            });

        [Fact]
        public Task BeginShutdown_WhenLifecycleNotificationThrows_StillStartsCancellationAndPropagates() =>
            _application.RunAsync(async () =>
            {
                Setup setup = Create();
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration = setup.Cancellation.Token.Register(
                    () => cancelled.TrySetResult());
                Assert.True(setup.Model.TryBeginCancellableCaptureDataOperation(
                    setup.Cancellation,
                    setup.Route,
                    out IDisposable recording));
                var failure = new InvalidOperationException("The lifecycle subscriber failed.");
                PropertyChangedEventHandler throwing = (_, e) =>
                {
                    if (e.PropertyName == nameof(CaptureAppModel.IsShuttingDown))
                    {
                        throw failure;
                    }
                };
                setup.Model.PropertyChanged += throwing;
                try
                {
                    using (recording)
                    {
                        try
                        {
                            InvalidOperationException thrown =
                                Assert.Throws<InvalidOperationException>(setup.Model.BeginShutdown);

                            Assert.Same(failure, thrown);
                            Assert.True(setup.Cancellation.IsCancellationRequested);
                            await cancelled.Task.WaitAsync(GateCapture.Wait);
                        }
                        finally
                        {
                            setup.Model.PropertyChanged -= throwing;
                        }
                    }
                }
                finally
                {
                    if (setup.Cancellation.IsCancellationRequested)
                    {
                        await GateCapture.UntilAsync(() => !setup.Model.IsCaptureDataOperationRunning)
                            .WaitAsync(GateCapture.Wait);
                    }
                    setup.Cancellation.Dispose();
                }
            });

        [Fact]
        public Task Stop_WhenOwnedRecordingMissesTheBudget_StaysBusyAndKeepsOwnershipForRetry() =>
            _application.RunAsync(async () =>
            {
                Setup setup = Create();
                setup.Model.CancellableOperationDrainBudget = TimeSpan.FromMilliseconds(100);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                IDisposable recording = null;
                using CancellationTokenRegistration registration = setup.Cancellation.Token.Register(() =>
                {
                    _ = ReleaseAsync();
                });
                async Task ReleaseAsync()
                {
                    await release.Task.WaitAsync(GateCapture.Wait);
                    recording.Dispose();
                }

                Assert.True(setup.Model.TryBeginCancellableCaptureDataOperation(
                    setup.Cancellation,
                    setup.Route,
                    out recording));

                CaptureOperationResult timedOut = await setup.Operations.SetRunningAsync(setup.Context, false)
                    .WaitAsync(GateCapture.Wait);

                Assert.Equal(CaptureOperationFailure.CaptureBusy, timedOut.Failure);
                Assert.True(setup.Controller.IsRunning);
                Assert.True(setup.Model.CanCancelOwnedManagedReplay(setup.Context));
                Assert.Equal(0, setup.Adapter.StopCount);

                release.SetResult();
                await GateCapture.UntilAsync(() => !setup.Model.IsCaptureDataOperationRunning)
                    .WaitAsync(GateCapture.Wait);
                CaptureOperationResult retried = await setup.Operations.SetRunningAsync(setup.Context, false)
                    .WaitAsync(GateCapture.Wait);
                Assert.True(retried.Succeeded);
                Assert.Equal(1, setup.Adapter.StopCount);
                setup.Cancellation.Dispose();
            });

        [Fact]
        public Task Stop_WhenControllerFaultsAfterTheOwnedReplayDrains_RemainsAvailableForRetry() =>
            _application.RunAsync(async () =>
            {
                Setup setup = Create();
                setup.Adapter.StopFailuresRemaining = 1;
                IDisposable recording = null;
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                using CancellationTokenRegistration registration = setup.Cancellation.Token.Register(() =>
                    dispatcher.BeginInvoke(new Action(() => recording.Dispose())));
                Assert.True(setup.Model.TryBeginCancellableCaptureDataOperation(
                    setup.Cancellation,
                    setup.Route,
                    out recording));

                InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await setup.Operations.SetRunningAsync(setup.Context, false)
                        .WaitAsync(GateCapture.Wait));

                Assert.Equal("The controller stop faulted.", failure.Message);
                CaptureTransitionFailure transition = Assert.IsType<CaptureTransitionFailure>(
                    CaptureTransitionFailure.Get(failure));
                Assert.True(transition.IsRunning);
                Assert.Equal(1, setup.Adapter.StopCount);
                Assert.True(setup.Controller.IsRunning);
                Assert.False(setup.Model.IsCaptureDataOperationRunning);
                Assert.False(setup.Model.CanCancelOwnedManagedReplay(setup.Context));
                Assert.True(setup.Model.CanStopCapture(setup.Context));
                Assert.True(setup.Model.CaptureCatalog.DescribeTarget(setup.Context).RecoveryRequired);

                CaptureOperationResult retried = await setup.Operations.SetRunningAsync(setup.Context, false)
                    .WaitAsync(GateCapture.Wait);

                Assert.True(retried.Succeeded);
                Assert.Equal(2, setup.Adapter.StopCount);
                Assert.False(setup.Controller.IsRunning);
                Assert.False(setup.Model.CaptureCatalog.DescribeTarget(setup.Context).RecoveryRequired);
                setup.Cancellation.Dispose();
            });

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public Task FatalCancellationCallback_PropagatesThroughStopOrClose_AfterCleanupAndAtTheBoundary(
            bool close,
            bool expiredBudget) =>
            _application.RunAsync(async () =>
            {
                Setup setup = Create();
                if (expiredBudget)
                {
                    setup.Model.CancellableOperationDrainBudget = TimeSpan.FromMilliseconds(1);
                }
                IDisposable recording = null;
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var fatalReported = new TaskCompletionSource<Exception>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                setup.Model.CancellableOperationFatalReporter = exception =>
                    fatalReported.TrySetResult(exception);
                using CancellationTokenRegistration fatal = setup.Cancellation.Token.Register(
                    () =>
                    {
                        dispatcher.InvokeAsync(
                            () => { },
                            DispatcherPriority.Background).Task
                            .WaitAsync(GateCapture.Wait).GetAwaiter().GetResult();
                        throw new InvalidProgramException("Fatal cancellation callback.");
                    });
                using CancellationTokenRegistration release = setup.Cancellation.Token.Register(
                    () => recording.Dispose());
                using CancellationTokenRegistration signal = setup.Cancellation.Token.Register(
                    () => dispatched.TrySetResult());
                if (expiredBudget)
                {
                    setup.Model.CancellableOperationCancellationDispatched = async () =>
                    {
                        await dispatched.Task.WaitAsync(GateCapture.Wait);
                        await GateCapture.UntilAsync(() => !setup.Model.IsCaptureDataOperationRunning)
                            .WaitAsync(GateCapture.Wait);
                        await Task.Delay(TimeSpan.FromMilliseconds(20));
                    };
                }
                Assert.True(setup.Model.TryBeginCancellableCaptureDataOperation(
                    setup.Cancellation,
                    setup.Route,
                    out recording));

                AggregateException failure = await Assert.ThrowsAsync<AggregateException>(async () =>
                {
                    Task operation = close
                        ? setup.Model.CanCloseAsync()
                        : setup.Operations.SetRunningAsync(setup.Context, false);
                    await operation.WaitAsync(GateCapture.Wait);
                });

                Assert.IsType<InvalidProgramException>(Assert.Single(failure.Flatten().InnerExceptions));
                await GateCapture.UntilAsync(() => !setup.Model.IsCaptureDataOperationRunning)
                    .WaitAsync(GateCapture.Wait);
                Assert.Equal(0, setup.Adapter.StopCount);
                Assert.False(setup.Model.IsClosing);
                Assert.True(setup.Model.CanStopCapture(setup.Context));
                Assert.False(fatalReported.Task.IsCompleted);
                setup.Cancellation.Dispose();
            });

        [Fact]
        public Task Stop_WhenAnotherOperationStartsAfterTheDrain_RefusesWithoutReleasingIt() =>
            _application.RunAsync(async () =>
            {
                Setup setup = Create();
                IDisposable recording = null;
                IDisposable unrelated = null;
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                using CancellationTokenRegistration registration = setup.Cancellation.Token.Register(() =>
                    dispatcher.BeginInvoke(new Action(() => recording.Dispose())));
                setup.Operations.OwnedManagedReplayDrained = () =>
                {
                    Assert.True(setup.Model.TryBeginCaptureDataOperation(out unrelated));
                    return Task.CompletedTask;
                };
                Assert.True(setup.Model.TryBeginCancellableCaptureDataOperation(
                    setup.Cancellation,
                    setup.Route,
                    out recording));

                CaptureOperationResult result = await setup.Operations.SetRunningAsync(setup.Context, false)
                    .WaitAsync(GateCapture.Wait);

                Assert.Equal(CaptureOperationFailure.CaptureBusy, result.Failure);
                Assert.True(setup.Controller.IsRunning);
                Assert.NotNull(unrelated);
                Assert.True(setup.Model.IsCaptureDataOperationRunning);
                unrelated.Dispose();
                setup.Cancellation.Dispose();
            });

        private static Setup Create()
        {
            var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
            var controller = new WebServiceDeviceCaptureController(
                "Owned route",
                DeviceType.GenericProxyDevice,
                false,
                new ProxyPortPool())
            {
                CaptureMethod = new TestCaptureMethod(new PreferencesModel
                {
                    PromptToDisableOnClose = false,
                }),
                IsRunning = true,
            };
            var context = new TestContext(controller);
            model.CaptureDeviceContexts.Add(context);
            var adapter = new Adapter(controller);
            var operations = new CaptureOperations(model, Dispatcher.CurrentDispatcher, _ => adapter);
            var route = new ManagedReplayRouteSelection(
                controller.SourceStamp.SourceId,
                Guid.NewGuid(),
                "Owned route",
                "http://127.0.0.1:8080");
            return new Setup(model, context, controller, adapter, operations, route, new CancellationTokenSource());
        }

        private sealed record Setup(
            CaptureAppModel Model,
            TestContext Context,
            WebServiceDeviceCaptureController Controller,
            Adapter Adapter,
            CaptureOperations Operations,
            ManagedReplayRouteSelection Route,
            CancellationTokenSource Cancellation);

        private sealed class TestCaptureMethod : ICaptureMethod
        {
            internal TestCaptureMethod(PreferencesModel preferences) => PreferencesModel = preferences;

            public ICaptureMethodParameters PreferencesModel { get; }

            public void Initialize(ICaptureAppModel appModel) => throw new NotSupportedException();

            public void Shutdown() => throw new NotSupportedException();

            public bool OwnsDataTable(string tableName) => throw new NotSupportedException();
        }

        private sealed class Adapter(WebServiceDeviceCaptureController controller) : ICaptureLifecycleAdapter
        {
            internal int StopCount { get; private set; }

            internal int StopFailuresRemaining { get; set; }

            public bool StopRequiresDataOperation => true;

            public CaptureOperationFailure GetAvailability(bool running, CaptureStartIntent intent) =>
                CaptureOperationFailure.None;

            public IDisposable BeginTransition(bool running) => new Transition();

            public Task StartAsync(CaptureStartIntent intent)
            {
                controller.IsRunning = true;
                return Task.CompletedTask;
            }

            public Task StopAsync(IProgress<WebProxyStopProgress> progress)
            {
                StopCount++;
                if (StopFailuresRemaining > 0)
                {
                    StopFailuresRemaining--;
                    throw new InvalidOperationException("The controller stop faulted.");
                }
                controller.IsRunning = false;
                return Task.CompletedTask;
            }

            private sealed class Transition : IDisposable
            {
                public void Dispose()
                {
                }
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
