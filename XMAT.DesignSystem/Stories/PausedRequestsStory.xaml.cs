// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.DesignSystem
{
    // The real Breakpoints view in each setup and pause state. Captures never start; requests pause on a clock that
    // moves only when the page moves it, so every picture shows the same times left.
    public partial class PausedRequestsStory : Story
    {
        private const string Url = "http://127.0.0.1:8000/lobby/join";
        private const string ListeningEndpoint = "127.0.0.1:8888";

        private static readonly Uri TargetUri = new(Url);

        public PausedRequestsStory()
        {
            InitializeComponent();

            Show(StoppedView, NewCapture());

            WebServiceDeviceCaptureController drafted = NewCapture();
            BreakpointsPresenter draft = BreakpointsPresenter.For(drafted);
            draft.DraftPause = true;
            draft.DraftUrl = Url;
            Show(DraftView, drafted);

            WebServiceDeviceCaptureController applied = NewCapture();
            applied.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
            Show(AppliedView, applied);

            WebServiceDeviceCaptureController planned = NewCapture();
            planned.ApplyBreakpointConfiguration(PlanConfiguration());
            Show(PlanView, planned);

            Show(UnsupportedView, NewCapture(DeviceType.LocalPC));

            var armed = new SampleRun(BreakpointStage.Request);
            armed.Update();
            Show(ArmedView, armed.Capture);

            var pending = new SampleRun(BreakpointStage.Request);
            pending.Pause(41, "POST", 312);
            pending.Wait(4);
            pending.Pause(42, "GET", 0);
            pending.Wait(5);
            pending.Pause(44, "POST", 296);
            pending.Wait(3);
            pending.Update();
            Show(PendingView, pending.Capture);
            OnFirstLoad(PendingView, () => PendingView.PauseGrid.SelectedIndex = 0);

            var origin = new SampleRun(BreakpointStage.OriginResponse);
            origin.Pause(61, "GET", 0, responseBody: 1434);
            origin.Wait(6);
            origin.Pause(63, "POST", 288, responseBody: 1502);
            origin.Wait(4);
            origin.Update();
            Show(OriginView, origin.Capture);
            OnFirstLoad(OriginView, () => OriginView.PauseGrid.SelectedIndex = 0);

            var chained = new SampleRun(Plan());
            chained.PausePlanState(81, 80, "POST", 192, 840);
            chained.Update();
            Show(ChainedView, chained.Capture);
            OnFirstLoad(ChainedView, () => ChainedView.PauseGrid.SelectedIndex = 0);

            var full = new SampleRun(BreakpointStage.Request);
            for (int index = 0; index < BreakpointCoordinator.MaximumQueueCapacity; index++)
            {
                bool poll = index % 3 == 2;
                full.Pause(101 + index, poll ? "GET" : "POST", poll ? 0 : 280 + (index * 7 % 40));
                full.Wait(0.5);
            }
            full.Update();
            Show(FullView, full.Capture);
            OnFirstLoad(FullView, () => ScrollToQueue(FullView));

            // Shown a second before the oldest pause's 30 seconds end; Resume is chosen after they have.
            var expired = new SampleRun(BreakpointStage.Request);
            expired.Pause(51, "POST", 318);
            expired.Wait(8);
            expired.Pause(52, "POST", 305);
            expired.Wait(9);
            expired.Pause(53, "GET", 0);
            expired.Wait(12);
            expired.Update();
            Show(ExpiredView, expired.Capture);
            expired.Wait(1);
            OnFirstLoad(ExpiredView, () =>
            {
                ExpiredView.PauseGrid.SelectedIndex = 0;
                ExpiredView.ResumeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            });

            var revoked = new SampleRun(BreakpointStage.Request);
            revoked.Pause(71, "POST", 301);
            revoked.Wait(3);
            revoked.Update();
            revoked.Revoke();
            Show(RevokedView, revoked.Capture);
        }

        private static WebServiceDeviceCaptureController NewCapture(DeviceType type = DeviceType.GenericProxyDevice) =>
            new("Sample device", type, readOnly: false);

        private static BreakpointConfiguration Pausing(BreakpointStage stage) =>
            new(LocalTestCapture: true, PauseEnabled: true, Target: BreakpointTarget.Create(Url, stage, nameof(Url)));

        private static BreakpointConfiguration PlanConfiguration() =>
            new(LocalTestCapture: true, PauseEnabled: true, Target: null, Plan: Plan());

        private static BreakpointPlan Plan() =>
            CompileBreakpointPlanOperation.Compile(new(
                1,
                BreakpointTargetScope.AnyHttpOrigin,
                new(
                    new(
                        "http://127.0.0.1:8000/lobby/*",
                        "POST",
                        HttpRequestMatchMode.Glob,
                        HttpRequestMatchComparison.Native),
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse,
                    new HashSet<int> { 200, 201 })));

        private static void Show(BreakpointsView view, WebServiceDeviceCaptureController capture)
        {
            view.Presenter = BreakpointsPresenter.For(capture);

            // The page has no capture list, so Show request says why, as a capture does for a pause without a row.
            view.ShowRequest = row => BreakpointsPresenter.Text("BREAKPOINTS_SHOW_NO_ROW", row.RequestNumber);

            // A view as tall as its content has nothing to scroll, so the wheel scrolls the page, as over other examples.
            if (double.IsNaN(view.Height))
            {
                view.PreviewMouseWheel += (_, e) =>
                {
                    if (e.Handled || VisualTreeHelper.GetParent(view) is not UIElement parent)
                    {
                        return;
                    }
                    e.Handled = true;
                    parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                    {
                        RoutedEvent = MouseWheelEvent,
                        Source = view,
                    });
                };
            }
        }

        private static void OnFirstLoad(FrameworkElement view, Action act)
        {
            void Once(object sender, RoutedEventArgs e)
            {
                view.Loaded -= Once;
                act();
            }

            view.Loaded += Once;
        }

        private static void ScrollToQueue(BreakpointsView view)
        {
            view.UpdateLayout();
            var content = (Visual)view.Scroller.Content;
            view.Scroller.ScrollToVerticalOffset(view.QueueHeading.TransformToAncestor(content).Transform(default).Y);
        }

        // An armed run without a proxy: its queue on a clock of its own, and the operator the view decides through.
        private sealed class SampleRun
        {
            private readonly StoryClock _clock = new();
            private BreakpointCoordinator _queue;
            private BreakpointOperator _operator;

            internal SampleRun(BreakpointStage stage)
            {
                BreakpointConfiguration setup = Pausing(stage);
                Initialize(setup, new BreakpointCoordinator(setup.Target, clock: _clock));
            }

            internal SampleRun(BreakpointPlan plan)
            {
                BreakpointConfiguration setup =
                    new(LocalTestCapture: true, PauseEnabled: true, Target: null, Plan: plan);
                Initialize(setup, new BreakpointCoordinator(plan, clock: _clock));
            }

            private void Initialize(BreakpointConfiguration setup, BreakpointCoordinator queue)
            {
                Capture = NewCapture();
                Capture.ApplyBreakpointConfiguration(setup);
                _queue = queue;
                _operator = new BreakpointOperator(_queue, Guid.NewGuid());
                _operator.PublishCaptureIdentity(
                    new BreakpointCaptureIdentity(Guid.NewGuid(), 1));
                Capture.Breakpoints.BeginRun(_operator, ListeningEndpoint);
                Capture.IsRunning = true;
            }

            internal WebServiceDeviceCaptureController Capture { get; private set; }

            // Waits until the pause is decided or its queue ends, whatever the clock says.
            internal void Pause(int number, string method, int requestBody, int responseBody = 0)
            {
                var request = new ClientRequest { RequestNumber = number, Method = method, BodyBytes = new byte[requestBody] };
                ServerResponse response = _queue.Stage == BreakpointStage.Request
                    ? null
                    : new ServerResponse { Status = "200", BodyBytes = new byte[responseBody] };
                _ = _queue.PauseAsync(request, TargetUri, CancellationToken.None, response);
            }

            internal void PausePlanState(
                int requestNumber,
                int responseNumber,
                string method,
                int requestBody,
                int responseBody)
            {
                BreakpointFlight requestFlight = _queue.BeginFlight(method, TargetUri);
                var request = new ClientRequest
                {
                    RequestNumber = requestNumber,
                    Method = method,
                    BodyBytes = new byte[requestBody],
                };
                _ = _queue.PauseAsync(
                    requestFlight,
                    BreakpointStage.Request,
                    request,
                    TargetUri,
                    CancellationToken.None);
                BreakpointFlight responseFlight = _queue.BeginFlight(method, TargetUri);
                _ = responseFlight.TryPause(BreakpointStage.Request, status: null);
                var forwarded = new ClientRequest
                {
                    RequestNumber = responseNumber,
                    Method = method,
                };
                _ = _queue.PauseAsync(
                    responseFlight,
                    BreakpointStage.OriginResponse,
                    forwarded,
                    TargetUri,
                    CancellationToken.None,
                    new ServerResponse { Status = "200", BodyBytes = new byte[responseBody] },
                    EgressProvenance.Direct);
            }

            internal void Wait(double seconds) => _clock.Advance(TimeSpan.FromSeconds(seconds));

            internal void Update() => Capture.Breakpoints.ApplyView(_operator.Snapshot());

            internal void Revoke()
            {
                _ = _queue.RevokeAndDrainAsync();
                Capture.Breakpoints.MarkRevoked(_operator.Generation);
            }
        }

        // Its timers never fire, so a pause never expires by itself and every picture shows the same times left.
        private sealed class StoryClock : TimeProvider
        {
            private long _now;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp() => Interlocked.Read(ref _now);

            public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period) =>
                new StoppedTimer();

            internal void Advance(TimeSpan time) => Interlocked.Add(ref _now, time.Ticks);

            private sealed class StoppedTimer : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period) => true;

                public void Dispose()
                {
                }

                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }
}
