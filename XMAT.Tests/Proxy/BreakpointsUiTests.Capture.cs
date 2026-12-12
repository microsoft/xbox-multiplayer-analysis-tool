// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using XMAT.Models;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    // The Breakpoints tab in a capture's view: which capture it follows, Start's label, the indicator and Show request.
    public sealed partial class BreakpointsUiTests
    {
        private const string NightSky = "Night sky";

        // Windows' Night sky contrast theme, by the system colors that the high contrast theme uses.
        private static readonly (ResourceKey Key, string Color)[] NightSkyColors =
        {
            (SystemColors.WindowColorKey, "#000000"), (SystemColors.WindowTextColorKey, "#FFFFFF"),
            (SystemColors.HighlightColorKey, "#D6B4FD"), (SystemColors.HighlightTextColorKey, "#2B2B2B"),
            (SystemColors.GrayTextColorKey, "#A6A6A6"), (SystemColors.HotTrackColorKey, "#8080FF"),
            (SystemColors.ControlColorKey, "#000000"), (SystemColors.ControlTextColorKey, "#FFEE32"),
        };

        // Another capture's run changes, reported on another thread while it is hidden, change nothing here; showing it
        // again shows its pauses once, whether its refresh ran or still waits. A report from an ended run changes nothing.
        [Fact]
        public void SwitchingCaptures_ShowsOnlyTheShownCapturesPausesAndCatchesUpOnReturn()
        {
            Run(window =>
            {
                WebServiceDeviceCaptureController a = NewCapture(), b = NewCapture();
                using var runA = new TestRun(a, BreakpointStage.Request);
                using var runB = new TestRun(b, BreakpointStage.Request);
                runA.Pause(1);
                runB.Pause(2);
                TestCaptureContext contextA = Context(a), contextB = Context(b);
                CaptureConnectionView view = ShowCapture(window, contextA);
                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                BreakpointsView editor = view.BreakpointsEditor;
                BreakpointsPresenter presenterA = BreakpointsPresenter.For(a), presenterB = BreakpointsPresenter.For(b);
                Assert.Same(presenterA, editor.Presenter);
                Assert.Equal(new[] { 1 }, Numbers(editor));
                Follows(presenterA, presenterB);

                view.DataContext = contextB;
                WpfTestHost.Pump();
                Assert.Same(presenterB, view.Breakpoints);
                Assert.Same(presenterB, editor.Presenter);
                Assert.Equal(new[] { 2 }, Numbers(editor));
                Follows(presenterB, presenterA);

                // A pauses another request, reported on a worker thread while B is shown; A's refresh runs now.
                WpfTestHost.Complete(Task.Run(() => { _ = runA.Pause(3); }), Patience);
                WpfTestHost.Pump();
                Assert.Equal(new[] { 1, 3 }, presenterA.Rows.Select(row => row.RequestNumber));
                Assert.Equal(new[] { 2 }, Numbers(editor));
                Assert.Equal(Text("BREAKPOINTS_HEADER_PAUSED", 1), view.BreakpointsTab.Header);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 1), view.BreakpointStatus.Text);

                // A pauses a third, reported while B is shown, and A is shown again before its refresh runs.
                Assert.True(Task.Run(() => { _ = runA.Pause(4); }).Wait(Patience), "The report waited for the UI thread.");
                view.DataContext = contextA;
                Assert.Equal(new[] { 1, 3, 4 }, Numbers(editor));
                WpfTestHost.Pump();
                Assert.Equal(new[] { 1, 3, 4 }, Numbers(editor));
                Follows(presenterA, presenterB);
                Assert.Equal(Text("BREAKPOINTS_HEADER_PAUSED", 3), view.BreakpointsTab.Header);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 3), view.BreakpointStatus.Text);

                // A's run ends and the next one starts; a report from the ended run that arrives late changes nothing.
                var late = runA.Operator.Snapshot();
                runA.Dispose();
                using var nextA = new TestRun(a, BreakpointStage.Request);
                nextA.Pause(9);
                WpfTestHost.Pump();
                Assert.False(WpfTestHost.Complete(Task.Run(() => a.Breakpoints.ApplyView(late)), Patience));
                WpfTestHost.Pump();
                Assert.Equal(new[] { 9 }, Numbers(editor));
                Assert.Equal(Text("BREAKPOINTS_HEADER_PAUSED", 1), view.BreakpointsTab.Header);
            });
        }

        // By its key even when another row has its number; back on the Breakpoints tab, both selections are kept.
        [Fact]
        public void ShowRequest_SelectsThePausedRequestsOwnRowAndShowsItsRequest()
        {
            Run(window =>
            {
                var capture = NewCapture();
                var source = Guid.NewGuid();
                ProxyConnectionModel[] rows = AddRows(capture, source, (3, 3, "200"), (4, 4, "200"), (4, 40, "200"), (5, 5, "200"));
                using var run = new TestRun(capture, BreakpointStage.Request);
                run.Pause(4, row: rows[2].RowKey);
                CaptureConnectionView view = ShowCapture(window, Context(capture));
                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                BreakpointsView editor = view.BreakpointsEditor;
                BreakpointPauseRow paused = Assert.Single(editor.Presenter.Rows);
                editor.PauseGrid.SelectedItem = paused;
                Assert.Null(view.ConnectionList.SelectedItem);

                Click(editor.ShowRequestButton);
                WpfTestHost.Pump();

                Assert.Same(rows[2], view.ConnectionList.SelectedItem);
                Assert.True(view.ReqestResponseTab.IsSelected);
                DataGridCell focused = Assert.IsType<DataGridCell>(Keyboard.FocusedElement);
                Assert.Same(rows[2], focused.DataContext);
                Assert.True(view.ConnectionList.IsKeyboardFocusWithin);

                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                Assert.Same(rows[2], view.ConnectionList.SelectedItem);
                Assert.Same(paused, editor.PauseGrid.SelectedItem);
                Assert.Equal(string.Empty, editor.NoticeText.Text);
            });
        }

        // No row, a removed row, a search that hides it, or no longer paused; no selection, search or tab changes.
        [Fact]
        public void ShowRequest_SaysWhyItCannotAndChangesNothing()
        {
            Run(window =>
            {
                var capture = NewCapture();
                var source = Guid.NewGuid();
                ProxyConnectionModel[] rows = AddRows(capture, source, (4, 4, "200"), (5, 5, "503"));
                using var run = new TestRun(capture, BreakpointStage.Request);
                run.Pause(4, row: rows[0].RowKey);
                run.Pause(6);
                run.Pause(7, row: new CaptureRowKey(source, 1, 70, 70));
                CaptureConnectionView view = ShowCapture(window, Context(capture));
                view.BreakpointsTab.IsSelected = true;
                var search = (SearchBox)view.FindName("SearchBox");
                search.Text = "status:5xx";
                view.ApplySearch();
                WpfTestHost.Pump();
                Assert.Equal(new[] { rows[1] }, view.ConnectionList.Items.OfType<ProxyConnectionModel>());
                BreakpointsView editor = view.BreakpointsEditor;

                foreach ((int index, string refusal) in new[]
                    { (0, "BREAKPOINTS_SHOW_FILTERED"), (1, "BREAKPOINTS_SHOW_NO_ROW"), (2, "BREAKPOINTS_SHOW_REMOVED") })
                {
                    BreakpointPauseRow paused = editor.Presenter.Rows[index];
                    editor.PauseGrid.SelectedItem = paused;
                    Click(editor.ShowRequestButton);
                    WpfTestHost.Pump();

                    Assert.Equal(Text(refusal, paused.RequestNumber), editor.NoticeText.Text);
                    Assert.True(view.BreakpointsTab.IsSelected);
                    Assert.Null(view.ConnectionList.SelectedItem);
                    Assert.Equal("status:5xx", search.Text);
                    Assert.Equal(new[] { rows[1] }, view.ConnectionList.Items.OfType<ProxyConnectionModel>());
                }

                BreakpointPauseRow resumed = editor.Presenter.Rows[0];
                editor.PauseGrid.SelectedItem = resumed;
                Click(editor.ResumeButton);
                WpfTestHost.Pump();
                Assert.DoesNotContain(resumed, editor.Presenter.Rows);

                Assert.Equal(Text("BREAKPOINTS_DECISION_NOT_PENDING", 4), editor.ShowRequest(resumed));
                Assert.True(view.BreakpointsTab.IsSelected);
                Assert.Null(view.ConnectionList.SelectedItem);
            });
        }

        // Its label and accessible name say Start with Breakpoints exactly when the applied setup pauses traffic.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Start_SaysWhenItArmsTheBreakpoints(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook);
                ToggleButton start = view.StartButton;
                void Says(string label)
                {
                    WpfTestHost.Pump();
                    Assert.Equal(label, start.Content);
                    Assert.Equal(label, AutomationName(start));
                    Assert.Contains(Descendants(start).OfType<TextBlock>(), text => text.Text == label && text.IsVisible);
                }

                Says(CaptureConnectionView.StartTraceText);

                capture.ApplyBreakpointConfiguration(new BreakpointConfiguration(true, false, null));
                Says(CaptureConnectionView.StartTraceText);

                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.OriginResponse));
                Says(CaptureConnectionView.StartWithBreakpointsText);

                capture.IsRunning = true;
                Says(CaptureConnectionView.StopTraceText);

                capture.IsRunning = false;
                Says(CaptureConnectionView.StartWithBreakpointsText);

                // A start that applies a pending port change does not arm the breakpoints, so it starts as any capture does.
                BreakpointsPresenter presenter = BreakpointsPresenter.For(capture);
                capture.QueuePortChange(9001, () => { });
                Says(CaptureConnectionView.StartTraceText);
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED_PORT"), presenter.StatusText);

                capture.DiscardPortChange(() => { });
                Says(CaptureConnectionView.StartWithBreakpointsText);
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED_ARMS"), presenter.StatusText);

                capture.ApplyBreakpointConfiguration(BreakpointConfiguration.None);
                Says(CaptureConnectionView.StartTraceText);
            });
        }

        // The look's message, owned by the window, asks for Apply or Revert; the capture stays stopped with its setup and
        // draft as they were, and a pending port change waits too: no port change dialog opens.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Start_WithAnUnappliedSetup_AsksForApplyOrRevertAndStartsNothing(bool newLook, bool pendingPort)
        {
            Run(window =>
            {
                var capture = NewCapture();
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook);
                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                BreakpointsView editor = view.BreakpointsEditor;
                editor.PauseBox.IsChecked = true;
                editor.UrlBox.Text = Url;
                if (pendingPort)
                {
                    // Saving a port change is a transition that starts nothing, so the draft stays.
                    capture.QueuePortChange(9001, () => { });
                }
                Assert.True(editor.Presenter.IsDirty);
                Func<int> committed = Count(capture, WebServiceDeviceCaptureController.BreakpointConfigurationChanged);
                var boxes = new List<(Window Owner, string Text, string Caption, MessageBoxButton Button, MessageBoxImage Icon)>();
                var shown = new List<MessageWindow>();
                var spacing = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/XboxMultiplayerAnalysisTool;component/Styles/Spacing.xaml"),
                };
                MessageWindow.ShowInWindows = (owner, text, caption, button, icon, defaultResult) =>
                {
                    boxes.Add((owner, text, caption, button, icon));
                    return defaultResult;
                };
                MessageWindow.ShowModal = message =>
                {
                    shown.Add(message);
                    message.DefaultButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    return message.Result;
                };
                Application.Current.Resources.MergedDictionaries.Add(spacing);
                var dialogs = new PortChangeDialogs(applyNow: false);
                try
                {
                    Assert.True(WebServiceProxyCommands.StartStopCapture.CanExecute(true, view));

                    Invoke(view.StartButton);

                    string text = Text("BREAKPOINTS_START_UNAPPLIED");
                    if (newLook)
                    {
                        Assert.Empty(boxes);
                        MessageWindow message = Assert.Single(shown);
                        Assert.Same(window, message.Owner);
                        Assert.Equal((Text("BREAKPOINTS_START_TITLE"), text, MessageBoxImage.Information),
                            (message.Caption, message.Message, message.Severity));
                    }
                    else
                    {
                        Assert.Empty(shown);
                        Assert.Equal((window, text, Text("BREAKPOINTS_START_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information),
                            Assert.Single(boxes));
                    }
                    Assert.Equal((false, false, false), (capture.IsRunning, capture.IsTransitioning, view.StartButton.IsChecked == true));
                    Assert.Equal(BreakpointConfiguration.None, capture.Breakpoints.Configuration);
                    Assert.Equal(0, committed());
                    Assert.Equal((true, Url, true), (editor.Presenter.DraftPause, editor.Presenter.DraftUrl, editor.Presenter.IsDirty));
                    Assert.Equal(0, dialogs.Opened);
                    Assert.Equal(pendingPort ? 9001 : 0, (int)capture.PendingPort);
                }
                finally
                {
                    dialogs.Dispose();
                    MessageWindow.ShowInWindows = null;
                    MessageWindow.ShowModal = null;
                    Application.Current.Resources.MergedDictionaries.Remove(spacing);
                    if (pendingPort)
                    {
                        capture.DiscardPortChange(() => { });
                    }
                }
            });
        }

        // Apply now starts as the port applies, so it refuses an unapplied setup as Start does, keeping port and draft;
        // saving a new port starts nothing. The original look's messages answer with their default, applying nothing.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PortChange_ApplyNowWithAnUnappliedSetup_AsksForApplyOrRevertAndStartsNothing(bool alreadyPending)
        {
            Run(window =>
            {
                var capture = NewCapture();
                TestCaptureContext context = Context(capture);
                ShowCapture(window, context, newLook: false);
                using var messages = new ShownMessages(window);
                CaptureAppModel.AppModel.CaptureDeviceContexts.Add(context);
                BreakpointsPresenter presenter = BreakpointsPresenter.For(capture);
                int saves = 0, notices = 0;
                var statuses = new List<string>();
                void Noticed() => notices++;
                void Changed(object sender, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(BreakpointsPresenter.StatusText))
                    {
                        statuses.Add(presenter.StatusText);
                    }
                }
                var devices = new XMAT.ApplicationServices.CaptureDevices(
                    CaptureAppModel.AppModel, Dispatcher.CurrentDispatcher, save: () =>
                    {
                        saves++;
                        return Task.CompletedTask;
                    });
                presenter.Noticed += Noticed;
                presenter.PropertyChanged += Changed;
                var dialogs = new PortChangeDialogs(applyNow: true, port: 9001);
                try
                {
                    Assert.NotEqual(9001, (int)capture.Port);
                    presenter.DraftPause = true;
                    presenter.DraftUrl = Url;
                    if (alreadyPending)
                    {
                        // Saved earlier, so Apply now saves nothing.
                        capture.QueuePortChange(9001, () => { });
                    }
                    Assert.True(presenter.IsDirty);

                    WpfTestHost.Complete(CaptureConnectionView.ShowPortChangeAsync(context, capture, devices), Patience);

                    Assert.Equal((1, alreadyPending ? 0 : 1), (dialogs.Opened, saves));
                    Assert.Contains("The capture is changing state.", statuses);
                    Assert.Equal(
                        new ShownMessage(window, Text("BREAKPOINTS_START_TITLE"), Text("BREAKPOINTS_START_UNAPPLIED"),
                            MessageBoxImage.Information),
                        Assert.Single(messages.All));
                    Assert.Equal((false, false), (capture.IsRunning, capture.IsTransitioning));
                    Assert.Equal(9001, (int)capture.PendingPort);
                    Assert.Equal((true, Url, true), (presenter.DraftPause, presenter.DraftUrl, presenter.IsDirty));
                    Assert.Equal((0, (string)null), (notices, presenter.TakeNotice()));
                }
                finally
                {
                    dialogs.Dispose();
                    presenter.Noticed -= Noticed;
                    presenter.PropertyChanged -= Changed;
                    if (capture.HasPendingPort)
                    {
                        capture.DiscardPortChange(() => { });
                    }
                    window.Content = null;
                    WpfTestHost.Pump();
                    CaptureAppModel.AppModel.CaptureDeviceContexts.Remove(context);
                }
            });
        }

        // At the end of the toolbar's row in both looks, with a tooltip; the tab's header and accessible name say the same.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Indicator_SaysWhatTheBreakpointsDoFromAnyTab(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook);
                TextBlock indicator = view.BreakpointStatus;
                void Says(string text, string tip, string header)
                {
                    WpfTestHost.Pump();
                    Assert.True(view.ReqestResponseTab.IsSelected);
                    Assert.Equal(text.Length > 0, indicator.IsVisible);
                    Assert.Equal((text, tip), (indicator.Text, indicator.ToolTip as string ?? string.Empty));
                    Assert.Equal(header, view.BreakpointsTab.Header);
                    Assert.Equal(header, AutomationProperties.GetName(view.BreakpointsTab));
                }

                Says(string.Empty, string.Empty, Text("BREAKPOINTS_TITLE"));

                capture.ApplyBreakpointConfiguration(new BreakpointConfiguration(true, false, null));
                Says(Text("BREAKPOINTS_INDICATOR_LOCAL"), Text("BREAKPOINTS_INDICATOR_LOCAL_TIP"), Text("BREAKPOINTS_TITLE"));

                var run = new TestRun(capture, BreakpointStage.Request);
                try
                {
                    Says(Text("BREAKPOINTS_INDICATOR_ARMED"), Text("BREAKPOINTS_INDICATOR_TIP"), Text("BREAKPOINTS_HEADER_ARMED"));

                    run.Pause(1);
                    run.Pause(2);
                    Says(Text("BREAKPOINTS_INDICATOR_PAUSED", 2), Text("BREAKPOINTS_INDICATOR_TIP"),
                        Text("BREAKPOINTS_HEADER_PAUSED", 2));

                    Task drained = run.Queue.RevokeAndDrainAsync();
                    capture.Breakpoints.MarkRevoked(run.Operator.Generation);
                    WpfTestHost.Complete(drained, Patience);
                    Says(Text("BREAKPOINTS_INDICATOR_REVOKED"), Text("BREAKPOINTS_INDICATOR_TIP"), Text("BREAKPOINTS_HEADER_REVOKED"));
                }
                finally
                {
                    run.Dispose();
                }
                Says(Text("BREAKPOINTS_INDICATOR_LOCAL"), Text("BREAKPOINTS_INDICATOR_LOCAL_TIP"), Text("BREAKPOINTS_TITLE"));
            });
        }

        // Each new pause is spoken once from any tab, never the countdown. At run start the indicator, the tab's status and
        // the new look's timeline each speak once.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void NewPause_IsAnnouncedOnceByTheIndicatorAndTheCountdownIsSilent(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook);
                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                TextBlock indicator = view.BreakpointStatus;
                BreakpointsView editor = view.BreakpointsEditor;
                var announced = new List<UIElement>();
                LiveRegion.Announced += announced.Add;
                try
                {
                    using var run = new TestRun(capture, BreakpointStage.Request);
                    WpfTestHost.Pump();
                    var started = new List<UIElement> { indicator, editor.StatusText };
                    if (newLook)
                    {
                        RecordingIndicator capturing = view.TimelineView.CapturingIndicator;
                        started.Add((UIElement)capturing.Template.FindName("Label", capturing));
                    }
                    Assert.Equal(started.Count, announced.Count);
                    Assert.All(started, element => Assert.Contains(element, announced));

                    announced.Clear();
                    run.Pause(1);
                    WpfTestHost.Pump();
                    Assert.Equal(new UIElement[] { indicator }, announced);
                    run.Pause(2);
                    WpfTestHost.Pump();
                    Assert.Equal(new UIElement[] { indicator, indicator }, announced);
                    Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 2), indicator.Text);

                    announced.Clear();
                    BreakpointPauseRow first = editor.Presenter.Rows[0];
                    run.Clock.Advance(TimeSpan.FromSeconds(1.5));
                    PumpUntil(() => first.TimeLeftText == Text("BREAKPOINTS_SECONDS_LEFT", 29),
                        "The view's timer did not move the time left on.");
                    WpfTestHost.Pump();
                    Assert.Empty(announced);

                    view.ReqestResponseTab.IsSelected = true;
                    WpfTestHost.Pump();
                    announced.Clear();
                    run.Pause(3);
                    WpfTestHost.Pump();
                    Assert.Equal(new UIElement[] { indicator }, announced);
                    Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 3), indicator.Text);
                }
                finally
                {
                    LiveRegion.Announced -= announced.Add;
                }
            });
        }

        // The note that aborting doesn't undo the origin's work: at least 4.5:1 in both looks and every theme.
        [Theory]
        [InlineData(false, "Light")]
        [InlineData(false, "Dark")]
        [InlineData(false, NightSky)]
        [InlineData(true, "Light")]
        [InlineData(true, "Dark")]
        [InlineData(true, NightSky)]
        public void OriginNote_IsReadableInEveryLookAndTheme(bool newLook, string theme)
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.OriginResponse);
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook, theme: theme);
                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                TextBlock note = view.BreakpointsEditor.OriginNote;
                Assert.True(note.IsVisible);
                Assert.Equal(Text("BREAKPOINTS_ORIGIN_NOTE"), note.Text);

                Color text = Assert.IsType<SolidColorBrush>(note.Foreground).Color;
                Color behind = Behind(note);
                double contrast = ContrastRatio(text, behind);
                Assert.True(contrast >= 4.5, $"The origin note is {text} on {behind}: {contrast:F2}:1.");
            });
        }

        // At 1280 px the new look's toolbar keeps every action; the original look's, over the traffic pane only, keeps the
        // rest in More actions. Either look's indicator shows all of its text.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Toolbar_FitsAt1280WithTheLongestIndicator(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook, width: 1280);
                TextBlock indicator = view.BreakpointStatus;
                void Fits(string start, string says)
                {
                    WpfTestHost.Pump();
                    Assert.Equal((start, says), (view.StartButton.Content as string, indicator.Text));
                    ToolBar toolbar = view.CaptureToolbar;
                    if (newLook)
                    {
                        Assert.False(toolbar.HasOverflowItems, "An action moved to the toolbar's overflow.");
                    }
                    else
                    {
                        Assert.Equal(toolbar.HasOverflowItems, MoreActions(toolbar).IsVisible);
                    }
                    foreach (ButtonBase button in Descendants(toolbar).OfType<ButtonBase>().Where(button => button.IsVisible))
                    {
                        Rect bounds = Bounds(button, toolbar);
                        Assert.True(bounds.Left >= 0 && bounds.Right <= toolbar.ActualWidth + 1,
                            $"{button.Name} does not fit in the toolbar.");
                    }
                    Rect shown = Bounds(indicator, view);
                    Assert.True(indicator.IsVisible && shown.Left >= Bounds(toolbar, view).Right - 1 && shown.Right <= view.ActualWidth + 1,
                        "The indicator does not fit beside the toolbar.");
                    Assert.True(indicator.ActualWidth + 1 >= TextWidth(indicator),
                        $"The indicator shows {indicator.ActualWidth:F1} of {TextWidth(indicator):F1} pixels of its text.");
                }

                Fits(CaptureConnectionView.StartWithBreakpointsText, Text("BREAKPOINTS_INDICATOR_LOCAL"));

                var run = new TestRun(capture, BreakpointStage.Request);
                try
                {
                    for (int number = 1; number <= BreakpointCoordinator.MaximumQueueCapacity; number++)
                    {
                        run.Pause(number);
                    }
                    Fits(CaptureConnectionView.StopTraceText,
                        Text("BREAKPOINTS_INDICATOR_PAUSED", BreakpointCoordinator.MaximumQueueCapacity));

                    Task drained = run.Queue.RevokeAndDrainAsync();
                    capture.Breakpoints.MarkRevoked(run.Operator.Generation);
                    WpfTestHost.Complete(drained, Patience);
                    Fits(CaptureConnectionView.StopTraceText, Text("BREAKPOINTS_INDICATOR_REVOKED"));
                }
                finally
                {
                    run.Dispose();
                }
            });
        }

        // At 1280 px, actions that don't fit move to More actions rather than vanish (a PC capture arming breakpoints, an
        // Xbox capture's console actions); with room they return and the button hides.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OriginalLookToolbar_PutsWhatDoesNotFitInItsMoreActionsMenu(bool xbox)
        {
            Run(window =>
            {
                var capture = NewCapture();
                TestCaptureContext context = Context(capture);
                if (xbox)
                {
                    context = new TestCaptureContext(capture, "Breakpoints test", false, DeviceType.XboxConsole);
                }
                else
                {
                    capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                }
                CaptureConnectionView view = ShowCapture(window, context, newLook: false, width: 1280);
                ToolBar toolbar = view.CaptureToolbar;
                ToggleButton more = MoreActions(toolbar);
                FrameworkElement[] Moved() => toolbar.Items.OfType<FrameworkElement>()
                    .Where(item => item is not Separator && item.Visibility == Visibility.Visible && ToolBar.GetIsOverflowItem(item))
                    .ToArray();
                Assert.Equal(xbox ? CaptureConnectionView.StartTraceText : CaptureConnectionView.StartWithBreakpointsText,
                    view.StartButton.Content);
                FrameworkElement[] moved = Moved();
                Assert.Contains(view.ToolbarAutoScroll, moved);
                Assert.True(more.IsVisible, "The More actions button is hidden.");
                Assert.Equal(Text("TOOLBAR_MORE_ACTIONS"), AutomationName(more));
                Rect bounds = Bounds(more, toolbar);
                Assert.True(bounds.Left >= 0 && bounds.Right <= toolbar.ActualWidth + 1, "The More actions button is outside the toolbar.");

                try
                {
                    var peer = UIElementAutomationPeer.CreatePeerForElement(more);
                    ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                    WpfTestHost.Pump();
                    Assert.True(toolbar.IsOverflowOpen);
                    Assert.All(moved, item => Assert.True(item.IsVisible, $"{item.Name} is not in the open menu."));
                }
                finally
                {
                    toolbar.IsOverflowOpen = false;
                    WpfTestHost.Pump();
                }

                window.Width = 1920;
                WpfTestHost.Pump();
                Assert.False(toolbar.HasOverflowItems, "An action is still in the menu at 1920 pixels.");
                Assert.False(more.IsVisible);
                Assert.True(view.ToolbarAutoScroll.IsVisible);

                // The same actions move each round, and stay where they are between resizes.
                for (int round = 1; round <= 3; round++)
                {
                    window.Width = 1280;
                    WpfTestHost.Pump();
                    Assert.Equal(moved, Moved());
                    WpfTestHost.Pump();
                    Assert.Equal(moved, Moved());
                    Assert.True(more.IsVisible, $"The More actions button is hidden at 1280 pixels in round {round}.");

                    window.Width = 1920;
                    WpfTestHost.Pump();
                    WpfTestHost.Pump();
                    Assert.Empty(Moved());
                    Assert.False(more.IsVisible, $"The More actions button shows at 1920 pixels in round {round}.");
                }
            });
        }

        // Tab goes through the actions to More actions and Shift+Tab back, but not round from the first; Enter or Space
        // opens the menu on its first action, Space checks Auto Scroll, and Escape closes it back to More actions.
        [Fact]
        public void OriginalLookToolbar_WorksFromTheKeyboard()
        {
            Run(window =>
            {
                CaptureConnectionView view = ShowCapture(window, Context(NewCapture()), newLook: false);
                ToolBar toolbar = view.CaptureToolbar;
                ToggleButton more = MoreActions(toolbar);
                for (double width = 1280; !ToolBar.GetIsOverflowItem(view.ShapingButton) && width > 400; width -= 40)
                {
                    window.Width = width;
                    WpfTestHost.Pump();
                }
                Assert.True(ToolBar.GetIsOverflowItem(view.ShapingButton), "Network shaping did not move to the menu.");
                Assert.True(ToolBar.GetIsOverflowItem(view.ToolbarAutoScroll), "Auto Scroll did not move to the menu.");
                Assert.False(ToolBar.GetIsOverflowItem(view.StartButton), "Start moved to the menu.");
                Assert.True(view.ShapingButton.IsEnabled, "Network shaping is disabled.");
                Assert.True(more.IsVisible, "The More actions button is hidden.");
                Assert.False(view.AutoScroll);

                Assert.True(view.CheckButton.Focus());
                Assert.True(view.CheckButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                Assert.True(view.StartButton.IsKeyboardFocused, $"Tab from Proxy Setup Details goes to {Keyboard.FocusedElement}.");
                Assert.True(view.StartButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                Assert.True(more.IsKeyboardFocused, $"Tab from Start goes to {Keyboard.FocusedElement}.");
                Assert.True(more.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)));
                Assert.True(view.StartButton.IsKeyboardFocused, $"Shift+Tab from More actions goes to {Keyboard.FocusedElement}.");
                Assert.True(view.CheckButton.Focus());
                view.CheckButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
                Assert.False(more.IsKeyboardFocused, "Shift+Tab from Proxy Setup Details goes round to More actions.");

                InputDevice used = UseLast(Keyboard.PrimaryDevice);
                try
                {
                    Assert.True(more.Focus());
                    Press(more, Key.Enter);
                    WpfTestHost.Pump();
                    Assert.True(toolbar.IsOverflowOpen, "Enter did not open the menu.");
                    Assert.True(view.ShapingButton.IsKeyboardFocused, $"Keyboard focus is on {Keyboard.FocusedElement}.");

                    Press(view.ShapingButton, Key.Escape);
                    WpfTestHost.Pump();
                    Assert.False(toolbar.IsOverflowOpen, "Escape did not close the menu.");
                    Assert.True(more.IsKeyboardFocused, $"Escape from Network shaping goes to {Keyboard.FocusedElement}.");

                    UseLast(Keyboard.PrimaryDevice);
                    Press(more, Key.Space);
                    Release(more, Key.Space);
                    WpfTestHost.Pump();
                    Assert.True(toolbar.IsOverflowOpen, "Space did not open the menu.");
                    Assert.True(view.ShapingButton.IsKeyboardFocused, $"Keyboard focus is on {Keyboard.FocusedElement}.");

                    Assert.True(view.ToolbarAutoScrollButton.Focus());
                    Press(view.ToolbarAutoScrollButton, Key.Space);
                    Release(view.ToolbarAutoScrollButton, Key.Space);
                    WpfTestHost.Pump();
                    Assert.True(view.AutoScroll, "Space did not check Auto Scroll.");
                    Assert.True(toolbar.IsOverflowOpen, "Checking Auto Scroll closed the menu.");

                    Press(view.ToolbarAutoScrollButton, Key.Escape);
                    WpfTestHost.Pump();
                    Assert.False(toolbar.IsOverflowOpen, "Escape from Auto Scroll did not close the menu.");
                    Assert.True(more.IsKeyboardFocused, $"Escape from Auto Scroll goes to {Keyboard.FocusedElement}.");
                }
                finally
                {
                    UseLast(used);
                    toolbar.IsOverflowOpen = false;
                    WpfTestHost.Pump();
                }
            });
        }

        // It ends the toolbar's row, so it shows all of its text however the inspector is sized.
        [Fact]
        public void OriginalLookIndicator_ShowsWithTheInspectorDraggedClosed()
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.Request);
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook: false);
                GridSplitter splitter = view.InspectorSplitter;
                splitter.RaiseEvent(new DragStartedEventArgs(0, 0));
                splitter.RaiseEvent(new DragDeltaEventArgs(view.ActualWidth, 0));
                splitter.RaiseEvent(new DragCompletedEventArgs(view.ActualWidth, 0, false));
                WpfTestHost.Pump();
                ColumnDefinition inspector = ((Grid)splitter.Parent).ColumnDefinitions[2];
                Assert.True(inspector.ActualWidth < 1, $"The inspector is {inspector.ActualWidth:F1} pixels wide.");

                TextBlock indicator = view.BreakpointStatus;
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_ARMED"), indicator.Text);
                Rect shown = Bounds(indicator, view);
                Assert.True(indicator.IsVisible && shown.Left >= 0 && shown.Right <= view.ActualWidth + 1,
                    $"The indicator spans {shown.Left:F1} to {shown.Right:F1} of {view.ActualWidth:F1} pixels.");
                Assert.True(indicator.ActualWidth + 1 >= TextWidth(indicator),
                    $"The indicator shows {indicator.ActualWidth:F1} of {TextWidth(indicator):F1} pixels of its text.");
            });
        }

        // Here, that its draft was discarded as it started.
        [Fact]
        public void Notice_RaisedWhileAnotherCaptureIsShown_IsSaidOnceOnReturn()
        {
            Run(window =>
            {
                WebServiceDeviceCaptureController a = NewCapture(), b = NewCapture();
                TestCaptureContext contextA = Context(a), contextB = Context(b);
                CaptureConnectionView view = ShowCapture(window, contextA);
                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                BreakpointsView editor = view.BreakpointsEditor;
                editor.PauseBox.IsChecked = true;
                editor.UrlBox.Text = Url;
                Assert.True(BreakpointsPresenter.For(a).IsDirty);
                void Shows(TestCaptureContext context)
                {
                    view.DataContext = context;
                    WpfTestHost.Pump();
                }

                try
                {
                    Shows(contextB);
                    a.IsRunning = true;
                    WpfTestHost.Pump();
                    Assert.False(BreakpointsPresenter.For(a).IsDirty);
                    Assert.Equal(string.Empty, editor.NoticeText.Text);

                    Shows(contextA);
                    Assert.Equal(Text("BREAKPOINTS_NOTICE_DRAFT_DISCARDED"), editor.NoticeText.Text);

                    Shows(contextB);
                    Assert.Equal(string.Empty, editor.NoticeText.Text);
                    Shows(contextA);
                    Assert.Equal(string.Empty, editor.NoticeText.Text);
                }
                finally
                {
                    a.IsRunning = false;
                }
            });
        }

        [Fact]
        public void ReadOnlyCapture_DisablesTheBreakpointsTab()
        {
            Run(window =>
            {
                CaptureConnectionView view = ShowCapture(window, Context(NewCapture()));
                Assert.True(view.BreakpointsTab.IsEnabled && view.BreakpointsEditor.IsEnabled);

                view.DataContext = Context(NewCapture(readOnly: true), readOnly: true);
                WpfTestHost.Pump();

                Assert.False(view.BreakpointsTab.IsEnabled);
                Assert.False(view.BreakpointsEditor.IsEnabled);
                Assert.Equal(Text("BREAKPOINTS_TITLE"), view.BreakpointsTab.Header);
            });
        }

        // Text wraps, buttons move down and the tab scrolls; no part cuts off its text, and the grid scrolls sideways when
        // wider. New look at Comfort and dense spacing; the original ignores Windows' text size, so it is checked as is.
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public void LargestTextSize_KeepsTheTabInsideANarrowWindow(bool newLook, bool comfort)
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.OriginResponse);
                run.Pause(1, "OPTIONS", body: 1_234_567);
                run.Pause(22222, "DELETE");
                CaptureConnectionView view = ShowCapture(
                    window, Context(capture), newLook, width: 1024, textScale: 2.25, comfort: comfort);
                view.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                BreakpointsView editor = view.BreakpointsEditor;
                editor.PauseGrid.SelectedIndex = 0;
                WpfTestHost.Pump();
                Assert.True(editor.OriginNote.IsVisible);
                ScrollContentPresenter viewport = Descendants(editor.Scroller).OfType<ScrollContentPresenter>().First();
                var content = (Panel)editor.Scroller.Content;
                FrameworkElement[] parts = content.Children.OfType<FrameworkElement>()
                    .SelectMany(child => child is WrapPanel buttons ? buttons.Children.OfType<FrameworkElement>() : new[] { child })
                    .Where(part => part.IsVisible)
                    .ToArray();
                Assert.Contains(editor.PauseBox, parts);
                Assert.Contains(editor.StageBox, parts);
                Assert.Contains(editor.ShowRequestButton, parts);

                foreach (FrameworkElement part in parts)
                {
                    Rect bounds = Bounds(part, viewport);
                    Assert.True(bounds.Left >= -0.5 && bounds.Right <= viewport.ActualWidth + 0.5,
                        $"{part.Name} spans {bounds.Left:F1} to {bounds.Right:F1} of {viewport.ActualWidth:F1} pixels.");
                    if (part != editor.PauseGrid)
                    {
                        // A part's text can overflow the part, which then cuts it off.
                        foreach (TextBlock text in Shown(part))
                        {
                            InsideOf(text, part);
                        }
                    }
                }

                var cells = new List<string>();
                foreach (Control holder in Descendants(editor.PauseGrid).OfType<Control>()
                    .Where(holder => holder is DataGridCell or DataGridColumnHeader && holder.IsVisible))
                {
                    foreach (TextBlock text in Shown(holder))
                    {
                        InsideOf(text, holder);
                        Assert.True(text.TextWrapping != TextWrapping.NoWrap || text.ActualWidth + 1 >= TextWidth(text),
                            $"\"{text.Text}\" shows {text.ActualWidth:F1} of {TextWidth(text):F1} pixels.");
                        cells.Add(text.Text);
                    }
                }
                Assert.All(editor.PauseGrid.Columns, column => Assert.Contains((string)column.Header, cells));
                Assert.Contains("22222", cells);
                Assert.Contains("DELETE", cells);

                Assert.Equal(Text("BREAKPOINTS_PAUSE"), AutomationName(editor.PauseBox));
                Assert.Equal(Text("BREAKPOINTS_LOCAL_TEST"), AutomationName(editor.LocalTestBox));
                if (newLook)
                {
                    Assert.True(editor.Scroller.ScrollableHeight > 0, "The tab does not scroll down.");
                }
            });
        }

        private static IEnumerable<TextBlock> Shown(DependencyObject element) =>
            Descendants(element).OfType<TextBlock>().Where(text => text.IsVisible && !string.IsNullOrEmpty(text.Text));

        private static void InsideOf(TextBlock text, FrameworkElement holder)
        {
            Rect bounds = Bounds(text, holder);
            Assert.True(bounds.Left >= -0.5 && bounds.Right <= holder.ActualWidth + 0.5 && bounds.Bottom <= holder.ActualHeight + 0.5,
                $"\"{text.Text}\" spans {bounds.Left:F1} to {bounds.Right:F1} of {holder.ActualWidth:F1} pixels and ends at " +
                $"{bounds.Bottom:F1} of {holder.ActualHeight:F1} in {holder.GetType().Name} {holder.Name}.");
        }

        private static ToggleButton MoreActions(ToolBar toolbar) =>
            Assert.IsType<ToggleButton>(toolbar.Template.FindName("OverflowButton", toolbar));

        // With the look, theme, text size and spacing given, and the main window's background, text color and font size.
        private static CaptureConnectionView ShowCapture(
            Window window, TestCaptureContext context, bool newLook = true, double width = 1280, string theme = "Light",
            double textScale = 1, bool comfort = true)
        {
            LookState.Current.IsNewLook = newLook;
            ResourceDictionary look = ThemeManager.CreateLook(newLook);
            bool highContrast = theme == NightSky;
            ThemeManager.LoadTheme(look, highContrast ? "Light" : theme, newLook, highContrast);
            if (highContrast)
            {
                foreach ((ResourceKey key, string color) in NightSkyColors)
                {
                    look[key] = (Color)ColorConverter.ConvertFromString(color);
                }
            }
            if (newLook && !comfort)
            {
                ComfortView.Apply(look, on: false);
            }
            if (textScale != 1)
            {
                TextScale.Apply(look, textScale);
            }
            window.Resources = look;
            window.SetResourceReference(Control.BackgroundProperty, "SurfaceCanvasBrush");
            window.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
            window.SetResourceReference(Control.FontSizeProperty, "BaseFontSize");
            window.UseLayoutRounding = newLook;
            window.Width = width;
            window.Height = 720;
            var view = new CaptureConnectionView { AutoScroll = false };
            view.ConnectionList.IsSynchronizedWithCurrentItem = false;
            view.DataContext = context;
            WpfTestHost.Show(window, view);
            window.Activate();
            WpfTestHost.Pump();
            return view;
        }

        // SHOWN's events each have one of the view's handlers, and HIDDEN's none.
        private static void Follows(BreakpointsPresenter shown, BreakpointsPresenter hidden)
        {
            Assert.Equal(new[] { 1, 1, 1, 1 }, Handlers(shown));
            Assert.Equal(new[] { 0, 0, 0, 0 }, Handlers(hidden));
        }

        private static TestCaptureContext Context(WebServiceDeviceCaptureController capture, bool readOnly = false) =>
            new(capture, "Breakpoints test", readOnly, DeviceType.GenericProxyDevice);

        private static ProxyConnectionModel[] AddRows(
            WebServiceDeviceCaptureController capture, Guid source, params (int Number, long RowId, string Status)[] rows) =>
            rows.Select(row =>
            {
                ProxyConnectionModel model = CaptureTimelineTestData.Create(row.Number, status: row.Status);
                model.RowKey = new CaptureRowKey(source, 1, row.RowId, row.RowId);
                capture.ProxyConnections.Add(model);
                return model;
            }).ToArray();

        private static int[] Numbers(BreakpointsView view) =>
            view.PauseGrid.Items.Cast<BreakpointPauseRow>().Select(row => row.RequestNumber).ToArray();

        private static string AutomationName(UIElement element) =>
            UIElementAutomationPeer.CreatePeerForElement(element).GetName();

        // Clicks BUTTON as a screen reader does, through its automation peer.
        private static void Invoke(ButtonBase button)
        {
            AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            WpfTestHost.Pump();
        }

        private static Rect Bounds(UIElement element, Visual ancestor) =>
            element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

        private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, index);
                yield return child;
                foreach (DependencyObject descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }

        private static double TextWidth(TextBlock text) =>
            new FormattedText(text.Text, CultureInfo.CurrentUICulture, text.FlowDirection,
                new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, Brushes.Black,
                VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace + text.Padding.Left + text.Padding.Right;

        // The color of the first opaque background behind ELEMENT.
        private static Color Behind(DependencyObject element)
        {
            for (DependencyObject node = VisualTreeHelper.GetParent(element); node != null; node = VisualTreeHelper.GetParent(node))
            {
                Brush background = node switch
                {
                    Panel panel => panel.Background,
                    Border border => border.Background,
                    _ => null,
                };
                if (background is SolidColorBrush { Opacity: 1 } solid && solid.Color.A == 255)
                {
                    return solid.Color;
                }
            }
            Assert.Fail("Nothing opaque is behind the element.");
            return default;
        }

        private static double ContrastRatio(Color first, Color second)
        {
            static double Luminance(Color color)
            {
                static double Linear(byte component)
                {
                    double value = component / 255.0;
                    return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
                }

                return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
            }

            double a = Luminance(first), b = Luminance(second);
            return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
        }
    }
}
