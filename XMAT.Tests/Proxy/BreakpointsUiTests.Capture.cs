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
                try
                {
                    using var dialogs = new PortChangeDialogs(applyNow: false);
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
                try
                {
                    using var dialogs = new PortChangeDialogs(applyNow: true, port: 9001);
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

                using (var run = new TestRun(capture, BreakpointStage.Request))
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
                run.Pause(1);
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

                using (var run = new TestRun(capture, BreakpointStage.Request))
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
            });
        }

        [Fact]
        public void NewLookOverflowKeepsMenuAndFocusWhenIndicatorGrows()
        {
            Run(window =>
            {
                var capture = NewCapture();
                Assert.True(capture.Shaping.Apply(NetworkShapingProfile.Preset("avg")));
                using var run = new TestRun(capture, BreakpointStage.Request);
                _ = run.Pause(1);
                CaptureConnectionView view =
                    ShowCapture(window, Context(capture), newLook: true, width: 700, textScale: 2.25);
                ToolBar toolbar = view.CaptureToolbar;
                ToggleButton more = MoreActions(toolbar);
                Assert.True(toolbar.HasOverflowItems);
                Assert.True(ToolBar.GetIsOverflowItem(view.ShapingButton));
                toolbar.IsOverflowOpen = true;
                WpfTestHost.Pump();
                Assert.True(view.ShapingButton.IsEnabled);
                Assert.True(view.ShapingButton.Focus());
                Assert.True(view.ShapingButton.IsKeyboardFocused);

                for (int number = 2; number <= 10; number++)
                {
                    _ = run.Pause(number);
                }
                WpfTestHost.Pump();

                Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 10), view.BreakpointStatus.Text);
                Assert.True(toolbar.IsOverflowOpen);
                Assert.True(view.ShapingButton.IsKeyboardFocused);
                Assert.True(more.IsVisible);
                Rect bounds = Bounds(more, toolbar);
                Assert.True(bounds.Left >= 0 && bounds.Right <= toolbar.ActualWidth + 1);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BreakpointIndicatorFormattingComesFromTheLook(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook);
                TextBlock indicator = view.BreakpointStatus;

                if (newLook)
                {
                    Assert.Equal(TextWrapping.Wrap, indicator.TextWrapping);
                    Assert.Equal(TextTrimming.None, indicator.TextTrimming);
                    Assert.Equal(HorizontalAlignment.Stretch, indicator.HorizontalAlignment);
                    Assert.Equal(TextAlignment.Right, indicator.TextAlignment);
                    Assert.True(view.ShapingStatus.IsVisible);
                    Assert.Equal(view.ShapingStatus.Margin, indicator.Margin);
                    Assert.Same(view.ShapingStatus.Foreground, indicator.Foreground);
                    var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
                    Rect slot = LayoutInformation.GetLayoutSlot(indicator);
                    Rect bounds = Bounds(indicator, layout);
                    Assert.True(
                        indicator.Margin.Left > 0 && indicator.Margin.Right > 0,
                        "The indicator did not inherit the toolbar status spacing.");
                    Assert.InRange(bounds.Left - slot.Left, indicator.Margin.Left - 0.5, indicator.Margin.Left + 0.5);
                    Assert.InRange(
                        slot.Right - bounds.Right,
                        indicator.Margin.Right - 0.5,
                        indicator.Margin.Right + 0.5);
                }
                else
                {
                    var baseline = new TextBlock
                    {
                        Style = Assert.IsType<Style>(view.FindResource("ToolbarStatusTextStyle")),
                    };
                    Assert.Equal(baseline.TextWrapping, indicator.TextWrapping);
                    Assert.Equal(baseline.TextTrimming, indicator.TextTrimming);
                    Assert.Equal(baseline.HorizontalAlignment, indicator.HorizontalAlignment);
                    Assert.Equal(baseline.TextAlignment, indicator.TextAlignment);
                }
            });
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(2.25)]
        public void SingleRowIndicator_RoundsFractionalNaturalWidthUp(double textScale)
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                CaptureConnectionView view =
                    ShowCapture(window, Context(capture), newLook: true, width: 2000, textScale: textScale);
                var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
                TextBlock indicator = view.BreakpointStatus;
                var oneLine = new TextBlock
                {
                    Text = indicator.Text,
                    FontFamily = indicator.FontFamily,
                    FontSize = indicator.FontSize,
                    FontStretch = indicator.FontStretch,
                    FontStyle = indicator.FontStyle,
                    FontWeight = indicator.FontWeight,
                    TextWrapping = TextWrapping.NoWrap,
                };
                oneLine.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

                Assert.Equal(Text("BREAKPOINTS_INDICATOR_LOCAL"), indicator.Text);
                Assert.False(layout.IsStatusWrapped);
                Assert.Equal(TextWrapping.Wrap, indicator.TextWrapping);
                Assert.Equal(TextTrimming.None, indicator.TextTrimming);
                Assert.Null(LayoutInformation.GetLayoutClip(indicator));
                Assert.True(indicator.ActualWidth + 1 >= TextWidth(indicator));
                Assert.InRange(indicator.ActualHeight, oneLine.DesiredSize.Height - 1, oneLine.DesiredSize.Height + 1);
            });
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(2.25)]
        public void WrappedIndicator_RoundsFractionalNaturalWidthUp(double textScale)
        {
            Run(window =>
            {
                var capture = NewCapture();
                Assert.True(capture.Shaping.Apply(NetworkShapingProfile.Preset("avg")));
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                CaptureConnectionView view =
                    ShowCapture(window, Context(capture), newLook: true, width: 700, textScale: textScale);
                var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
                TextBlock indicator = view.BreakpointStatus;
                double startingFontSize = indicator.FontSize;
                double adjustedFontSize =
                    FontSizeWithDeviceFraction(
                        indicator,
                        minimumFraction: 0.2,
                        maximumFraction: 0.3,
                        maximumAdjustment: 1);
                Assert.True(
                    double.IsFinite(adjustedFontSize),
                    $"No font size within 1 DIP of {startingFontSize:F2} gives the indicator a 0.2-0.3 device-pixel fraction.");
                Assert.InRange(Math.Abs(adjustedFontSize - startingFontSize), 0, 1);
                indicator.FontSize = adjustedFontSize;
                WpfTestHost.Pump();
                double unroundedExtent = TextWidth(indicator) + indicator.Margin.Left + indicator.Margin.Right;
                double deviceExtent = unroundedExtent * VisualTreeHelper.GetDpi(indicator).DpiScaleX;
                double fraction = deviceExtent - Math.Floor(deviceExtent);

                Assert.True(layout.IsStatusWrapped);
                Assert.True(indicator.IsVisible);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_LOCAL"), indicator.Text);
                Assert.True(
                    unroundedExtent < layout.ActualWidth * 0.45,
                    "The wrapped allocation does not give the indicator its full natural width.");
                Assert.InRange(fraction, 0.2, 0.3);
                Rect first = indicator.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
                Rect last = indicator.ContentEnd.GetCharacterRect(System.Windows.Documents.LogicalDirection.Backward);
                AssertFiniteCharacterRect(first, "first");
                AssertFiniteCharacterRect(last, "last");
                Assert.InRange(Math.Abs(first.Top - last.Top), 0, 0.5);
                Assert.True(
                    last.Bottom <= indicator.ActualHeight + 0.5,
                    "The indicator does not render on one complete line.");
                double contentSlotWidth =
                    Math.Max(
                        0,
                        LayoutInformation.GetLayoutSlot(indicator).Width - indicator.Margin.Left -
                        indicator.Margin.Right);
                Assert.True(
                    contentSlotWidth >= TextWidth(indicator),
                    $"The indicator received {contentSlotWidth:F2} of {TextWidth(indicator):F2} pixels.");
                AssertNoLayoutClipThrough(indicator, view);
            });
        }

        [Fact]
        public void GenericIndicatorAloneForcesStatusWrap()
        {
            Run(window =>
            {
                var capture = NewCapture();
                Assert.True(capture.Shaping.Apply(NetworkShapingProfile.Preset("avg")));
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook: true, width: 2000);
                var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
                var statuses = (Grid)view.FindName("ToolbarStatusGroup");
                TextBlock indicator = view.BreakpointStatus;
                double chrome = window.ActualWidth - layout.ActualWidth;
                double targetWidth =
                    view.CaptureToolbar.DesiredSize.Width + statuses.DesiredSize.Width +
                    indicator.DesiredSize.Width / 2 +
                    chrome;

                indicator.Visibility = Visibility.Collapsed;
                window.Width = targetWidth;
                WpfTestHost.Pump();
                Assert.False(layout.IsStatusWrapped);

                indicator.Visibility = Visibility.Visible;
                WpfTestHost.Pump();
                Assert.True(layout.IsStatusWrapped);
            });
        }

        public static IEnumerable<object[]> StatusRowCases()
        {
            foreach (string scenario in
                new[]
                {
                    "upstream",
                    "invalid",
                    "direct-paused",
                    "xbox-pending",
                })
            {
                foreach (double width in
                    new[]
                    {
                        700d,
                        1024d,
                        1280d,
                    })
                {
                    foreach (double textScale in
                        new[]
                        {
                            1d,
                            2.25d,
                        })
                    {
                        yield return
                        [
                            scenario,
                            width,
                            textScale,
                        ];
                    }
                }
            }
        }

        [Theory]
        [MemberData(nameof(StatusRowCases))]
        public void StatusRow_KeepsBreakpointWholeAndReclaimsCollapsedGatewaySpace(
            string scenario,
            double width,
            double textScale)
        {
            Run(window =>
            {
                bool xbox = scenario == "xbox-pending";
                var capture = NewCapture(xbox ? DeviceType.XboxConsole : DeviceType.GenericProxyDevice);
                Assert.True(capture.Shaping.Apply(NetworkShapingProfile.Preset("avg")));
                if (scenario is "upstream" or "xbox-pending")
                {
                    capture.SetGatewayConfiguration(GatewayConfiguration("http://127.0.0.1:18080"));
                }
                else if (scenario == "invalid")
                {
                    capture.RestoreGatewayParameters(
                        new WebServiceDeviceCaptureController.GatewayParameterSnapshot(
                            nameof(CaptureGatewayMode.Upstream),
                            "http://127.1:8080",
                            nameof(GatewayAuthenticationKind.None),
                            CredentialId: null,
                            ConnectTimeoutSeconds: 15,
                            Malformed: false,
                            Configuration: null));
                    capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                }
                if (xbox)
                {
                    capture.Port = 9000;
                }
                CaptureConnectionView view =
                    ShowCapture(
                        window,
                        Context(capture, type: xbox ? DeviceType.XboxConsole : DeviceType.GenericProxyDevice),
                        newLook: true,
                        width: width,
                        textScale: textScale);
                TextBlock shaping = view.ShapingStatus;
                TextBlock gateway = view.GatewayStatus;
                TextBlock indicator = view.BreakpointStatus;
                var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
                var statuses = (Grid)view.FindName("ToolbarStatusGroup");

                void AssertLayout(bool? expectedWrapped = null)
                {
                    WpfTestHost.Pump();
                    Rect toolbarBounds = Bounds(view.CaptureToolbar, view);
                    TextBlock[] visible =
                        new[]
                        {
                            shaping,
                            gateway,
                            indicator,
                        }
                        .Where(status => status.IsVisible)
                        .ToArray();
                    foreach (TextBlock status in visible)
                    {
                        Rect bounds = Bounds(status, view);
                        Assert.True(bounds.Right <= view.ActualWidth + 1, $"{status.Name} extends past the view.");
                        Assert.True(
                            layout.IsStatusWrapped
                                ? bounds.Top >= toolbarBounds.Bottom - 1
                                : bounds.Left >= toolbarBounds.Right - 1,
                            $"{status.Name} covers the toolbar.");
                    }
                    foreach (TextBlock status in
                        new[]
                        {
                            shaping,
                            gateway,
                        }.Where(status => status.IsVisible))
                    {
                        Point start =
                            status.TranslatePoint(
                                new Point(Math.Min(2, status.ActualWidth / 2), status.ActualHeight / 2),
                                view);
                        DependencyObject hit = VisualTreeHelper.HitTest(view, start)?.VisualHit;
                        Assert.NotNull(hit);
                        Assert.True(ReferenceEquals(hit, status) || status.IsAncestorOf(hit));
                    }
                    if (indicator.IsVisible)
                    {
                        if (layout.IsStatusWrapped)
                        {
                            Rect first =
                                indicator.ContentStart.GetCharacterRect(
                                    System.Windows.Documents.LogicalDirection.Forward);
                            Rect last =
                                indicator.ContentEnd.GetCharacterRect(
                                    System.Windows.Documents.LogicalDirection.Backward);
                            AssertFiniteCharacterRect(first, "first");
                            AssertFiniteCharacterRect(last, "last");
                            Assert.True(
                                last.Bottom <= indicator.ActualHeight + 0.5,
                                "The wrapped breakpoint indicator is clipped.");
                            Assert.True(
                                last.Right <= indicator.ActualWidth + 1,
                                $"The last breakpoint indicator character ends at {last.Right:F2} of {indicator.ActualWidth:F2} pixels.");
                            for (var position = indicator.ContentStart;
                                position != null && position.CompareTo(indicator.ContentEnd) < 0;
                                position =
                                    position.GetNextInsertionPosition(
                                        System.Windows.Documents.LogicalDirection.Forward))
                            {
                                Rect character =
                                    position.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
                                AssertFiniteCharacterRect(character, "indicator");
                                Assert.True(
                                    character.Left >= -1 && character.Right <= indicator.ActualWidth + 1,
                                    $"A breakpoint indicator character spans {character.Left:F2} to {character.Right:F2} of {indicator.ActualWidth:F2} pixels.");
                            }
                            AssertNoLayoutClipThrough(indicator, view);
                            Rect inLayout = Bounds(indicator, layout);
                            Assert.True(
                                inLayout.Left >= -0.5 && inLayout.Top >= -0.5 &&
                                inLayout.Right <= layout.ActualWidth + 0.5 &&
                                inLayout.Bottom <= layout.ActualHeight + 0.5,
                                $"The indicator spans {inLayout} inside {layout.RenderSize}.");
                            if (Math.Abs(first.Top - last.Top) <= 0.5)
                            {
                                double contentSlotWidth =
                                    Math.Max(
                                        0,
                                        LayoutInformation.GetLayoutSlot(indicator).Width - indicator.Margin.Left -
                                        indicator.Margin.Right);
                                Assert.True(
                                    contentSlotWidth >= TextWidth(indicator),
                                    $"The indicator received {contentSlotWidth:F2} of {TextWidth(indicator):F2} pixels.");
                            }
                        }
                        else
                        {
                            Assert.Null(LayoutInformation.GetLayoutClip(indicator));
                            Assert.True(
                                indicator.ActualWidth + 1 >= TextWidth(indicator),
                                "The breakpoint indicator is clipped.");
                        }
                        Point center =
                            indicator.TranslatePoint(
                                new Point(indicator.ActualWidth / 2, indicator.ActualHeight / 2),
                                view);
                        DependencyObject hit = VisualTreeHelper.HitTest(view, center)?.VisualHit;
                        Assert.NotNull(hit);
                        Assert.True(ReferenceEquals(hit, indicator) || indicator.IsAncestorOf(hit));
                    }
                    else if (layout.IsStatusWrapped)
                    {
                        Assert.InRange(statuses.ActualWidth, view.ActualWidth - 1, view.ActualWidth + 1);
                    }
                    if (gateway.IsVisible)
                    {
                        Assert.True(gateway.ActualWidth > 0);
                        Assert.InRange(statuses.ColumnDefinitions[1].ActualWidth, 0.1, 180.5);
                    }
                    else
                    {
                        Assert.InRange(statuses.ColumnDefinitions[1].ActualWidth, 0, 0.5);
                        Assert.InRange(
                            statuses.ColumnDefinitions[0].ActualWidth,
                            statuses.ActualWidth - 0.5,
                            statuses.ActualWidth + 0.5);
                    }
                    if (expectedWrapped.HasValue)
                    {
                        Assert.Equal(expectedWrapped.Value, layout.IsStatusWrapped);
                    }
                }

                if (scenario == "upstream")
                {
                    AssertLayout(width == 700 ? true : null);
                    capture.SetGatewayConfiguration(
                        GatewayConfiguration("http://gateway-status-with-a-much-longer-name.example.test:18080"));
                    AssertLayout(width == 700 ? true : null);
                }
                else if (scenario == "direct-paused")
                {
                    AssertLayout();
                    using var run = new TestRun(capture, BreakpointStage.Request);
                    var waits = new List<Task<BreakpointWaitStatus>>
                    {
                        run.Pause(1),
                    };
                    AssertLayout();
                    Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 1), indicator.Text);
                    for (int number = 2; number <= BreakpointCoordinator.MaximumQueueCapacity; number++)
                    {
                        waits.Add(run.Pause(number));
                    }
                    AssertLayout();
                    Assert.Equal(
                        Text("BREAKPOINTS_INDICATOR_PAUSED", BreakpointCoordinator.MaximumQueueCapacity),
                        indicator.Text);
                    foreach (var row in
                        BreakpointsPresenter.For(capture).Rows.Where(row => row.RequestNumber != 1).ToArray())
                    {
                        _ = BreakpointsPresenter.For(capture).Decide(row, resume: true);
                    }
                    run.Update();
                    foreach (Task<BreakpointWaitStatus> wait in waits.Skip(1))
                    {
                        Assert.Equal(BreakpointWaitStatus.Resumed, WpfTestHost.Complete(wait, Patience));
                    }
                    Assert.Equal(1, Assert.Single(BreakpointsPresenter.For(capture).Rows).RequestNumber);
                    AssertLayout();
                    Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 1), indicator.Text);
                }
                else if (scenario == "xbox-pending")
                {
                    AssertLayout();
                    capture.QueuePortChange(9001, () => { });
                    AssertLayout(expectedWrapped: true);
                }
                else
                {
                    AssertLayout();
                }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ToolbarOverflow_RemainsStableAcrossWidthCrossings(bool newLook)
        {
            Run(window =>
            {
                CaptureConnectionView view = ShowCapture(window, Context(NewCapture()), newLook: newLook, width: 2000);
                ToolBar toolbar = view.CaptureToolbar;
                ToggleButton more = MoreActions(toolbar);
                var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
                double naturalToolbar = toolbar.DesiredSize.Width;
                int overflowSamples = 0;
                int crossings = 0;
                bool? previousOverflow = null;

                void Observe(string step, bool countCrossing)
                {
                    WpfTestHost.Pump();
                    bool overflow = toolbar.HasOverflowItems;
                    if (countCrossing && previousOverflow.HasValue && previousOverflow.Value != overflow)
                    {
                        crossings++;
                    }
                    if (countCrossing)
                    {
                        previousOverflow = overflow;
                    }
                    Assert.Equal(overflow, more.IsVisible);
                    if (overflow)
                    {
                        overflowSamples++;
                        if (newLook)
                        {
                            Assert.True(layout.IsStatusWrapped);
                        }
                        Rect bounds = Bounds(more, toolbar);
                        Assert.True(
                            bounds.Width > 1 && bounds.Left >= 0 && bounds.Right <= toolbar.ActualWidth + 1,
                            $"{step}: More actions spans {bounds.Left:F1} to {bounds.Right:F1} of {toolbar.ActualWidth:F1} pixels.");
                    }
                    else
                    {
                        Assert.InRange(Math.Abs(toolbar.DesiredSize.Width - naturalToolbar), 0, 0.5);
                    }
                }

                Assert.False(toolbar.HasOverflowItems);
                Assert.False(more.IsVisible);
                Assert.True(view.StartButton.Focus());
                bool reachedOutside = false;
                for (int step = 0; step < toolbar.Items.Count + 8; step++)
                {
                    Assert.NotSame(more, Keyboard.FocusedElement);
                    DependencyObject focused = Assert.IsAssignableFrom<DependencyObject>(Keyboard.FocusedElement);
                    if (!ReferenceEquals(focused, toolbar) && !toolbar.IsAncestorOf(focused))
                    {
                        reachedOutside = true;
                        break;
                    }
                    Assert.True(
                        Assert.IsAssignableFrom<UIElement>(focused).MoveFocus(
                            new TraversalRequest(FocusNavigationDirection.Next)));
                }
                Assert.True(reachedOutside, "Tab did not leave the toolbar.");

                for (double width = 1700; width >= 560; width -= 60)
                {
                    window.Width = 2000;
                    Observe("wide before jump", countCrossing: true);
                    window.Width = width;
                    Observe($"jump to {width:F0}", countCrossing: true);
                }

                window.Width = 2000;
                Observe("drag start", countCrossing: true);
                for (double width = 1700; width >= 560; width -= 60)
                {
                    window.Width = width;
                    Observe($"drag narrower to {width:F0}", countCrossing: true);
                }
                for (double width = 620; width <= 1700; width += 60)
                {
                    window.Width = width;
                    Observe($"drag wider to {width:F0}", countCrossing: true);
                }
                window.Width = 2000;
                Observe("final wide", countCrossing: true);

                Assert.True(overflowSamples > 0, "The sweep did not cross into overflow.");
                Assert.True(crossings >= 4, $"The sweeps crossed the overflow threshold {crossings} times.");
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ToolbarOverflow_SeparatorsStayBetweenRenderedActions(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.Request);
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook: newLook, width: 2000);
                ToolBar toolbar = view.CaptureToolbar;
                ToggleButton more = MoreActions(toolbar);
                var overflowCounts = new HashSet<int>();
                var suppressed = new HashSet<Separator>();
                var restored = new HashSet<Separator>();
                Dictionary<Separator, Visibility> separatorVisibility =
                    toolbar.Items.OfType<Separator>().ToDictionary(
                            separator => separator,
                            separator => separator.Visibility);

                void Inspect(double width)
                {
                    window.Width = width;
                    PumpToolbarOverflow($"resizing the {newLook} look to {width:F0}px");
                    foreach ((Separator separator, Visibility visibility) in separatorVisibility)
                    {
                        Assert.Equal(visibility, separator.Visibility);
                    }
                    Assert.Equal(toolbar.HasOverflowItems, more.IsVisible);
                    toolbar.IsOverflowOpen = toolbar.HasOverflowItems;
                    PumpToolbarOverflow($"opening More at {width:F0}px");
                    try
                    {
                        FrameworkElement[] strip = RenderedToolbarItems(toolbar, overflow: false);
                        FrameworkElement[] overflow = RenderedToolbarItems(toolbar, overflow: true);
                        AssertToolbarSeparatorGroups(strip, "strip", width);
                        AssertOverflowActions(overflow, toolbar.HasOverflowItems, width);
                        foreach (Separator separator in
                            toolbar.Items.OfType<Separator>().Where(
                                    separator => separator.Visibility == Visibility.Visible && separator.IsVisible))
                        {
                            if (AssertSeparatorAutomation(separator))
                            {
                                suppressed.Add(separator);
                            }
                            else if (suppressed.Contains(separator))
                            {
                                restored.Add(separator);
                            }
                        }
                        overflowCounts.Add(overflow.Count(item => item is not Separator));
                    }
                    finally
                    {
                        toolbar.IsOverflowOpen = false;
                        PumpToolbarOverflow($"closing More at {width:F0}px");
                    }
                }

                for (double width = 2000; width >= 560; width -= 20)
                {
                    Inspect(width);
                }
                Inspect(2000);

                Assert.Contains(0, overflowCounts);
                int maximum = overflowCounts.Max();
                Assert.True(maximum > 0, "No actions moved into More.");
                Assert.Equal(Enumerable.Range(0, maximum + 1), overflowCounts.OrderBy(count => count));
                Assert.NotEmpty(suppressed);
                Assert.True(suppressed.Overlaps(restored), "No suppressed separator returned to normal.");
            });
        }

        [Fact]
        public void ToolbarOverflow_KeepsFirstInternalSeparatorAndSuppressesOtherRuns()
        {
            Run(window =>
            {
                window.Resources = Look(newLook: true);
                var leadingFirst = new Separator();
                var leadingSecond = new Separator();
                var internalFirst = new Separator();
                var internalSecond = new Separator();
                var trailing = new Separator();
                var toolbar = new ToolBar
                {
                    Width = 800,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                toolbar.Items.Add(leadingFirst);
                toolbar.Items.Add(leadingSecond);
                toolbar.Items.Add(new Button
                {
                    Content = "A",
                    Width = 100,
                });
                toolbar.Items.Add(internalFirst);
                toolbar.Items.Add(internalSecond);
                toolbar.Items.Add(new Button
                {
                    Content = "B",
                    Width = 100,
                });
                toolbar.Items.Add(trailing);
                WpfTestHost.Show(window, toolbar);
                WpfTestHost.Pump();

                Assert.False(ToolbarOverflow.GetIsOrphanSeparator(internalFirst));
                Assert.Equal(1, internalFirst.Opacity);
                foreach (Separator separator in
                    new[]
                    {
                        leadingFirst,
                        leadingSecond,
                        internalSecond,
                        trailing,
                    })
                {
                    Assert.True(ToolbarOverflow.GetIsOrphanSeparator(separator));
                    Assert.Equal(0, separator.Opacity);
                }
                Assert.All(toolbar.Items.OfType<Separator>(), separator =>
                {
                    Assert.Equal(Visibility.Visible, separator.Visibility);
                    Assert.True(separator.ActualWidth > 0);
                });
            });
        }

        [Fact]
        public void ToolbarOverflow_UnloadRestoresAndRemountRecomputesSeparator()
        {
            Run(window =>
            {
                window.Resources = Look(newLook: true);
                var separator = new Separator();
                var toolbar = new ToolBar();
                toolbar.Resources = Look(newLook: true);
                ToolbarOverflow.SetSuppressOrphanSeparators(toolbar, true);
                toolbar.Items.Add(new Button
                {
                    Content = "A",
                });
                toolbar.Items.Add(separator);
                var host = new Border
                {
                    Child = toolbar,
                };
                WpfTestHost.Show(window, host);
                WpfTestHost.Pump();

                Assert.True(toolbar.IsLoaded);
                Assert.True(ToolbarOverflow.GetIsOrphanSeparator(separator));
                Assert.Equal(0, separator.Opacity);
                Assert.Equal(IsOffscreenBehavior.Offscreen, AutomationProperties.GetIsOffscreenBehavior(separator));

                host.Child = null;
                WpfTestHost.Pump();
                Assert.False(toolbar.IsLoaded);
                Assert.False(ToolbarOverflow.GetIsOrphanSeparator(separator));
                Assert.Equal(1, separator.Opacity);
                Assert.Equal(IsOffscreenBehavior.Default, AutomationProperties.GetIsOffscreenBehavior(separator));

                host.Child = toolbar;
                WpfTestHost.Pump();
                Assert.True(toolbar.IsLoaded);
                Assert.True(ToolbarOverflow.GetIsOrphanSeparator(separator));
                Assert.Equal(0, separator.Opacity);
                Assert.Equal(IsOffscreenBehavior.Offscreen, AutomationProperties.GetIsOffscreenBehavior(separator));
            });
        }

        [Fact]
        public void ToolbarOverflow_StaleUnloadedEventKeepsTracking()
        {
            Run(window =>
            {
                window.Resources = Look(newLook: true);
                var separator = new Separator();
                var following = new Button
                {
                    Content = "B",
                };
                var toolbar = new ToolBar();
                toolbar.Items.Add(new Button
                {
                    Content = "A",
                });
                toolbar.Items.Add(separator);
                toolbar.Items.Add(following);
                WpfTestHost.Show(window, toolbar);
                WpfTestHost.Pump();
                Assert.True(toolbar.IsLoaded);
                Assert.False(ToolbarOverflow.GetIsOrphanSeparator(separator));

                toolbar.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent, toolbar));
                Assert.True(toolbar.IsLoaded);
                following.Visibility = Visibility.Collapsed;
                WpfTestHost.Pump();

                Assert.True(ToolbarOverflow.GetIsOrphanSeparator(separator));
                Assert.Equal(0, separator.Opacity);
                Assert.Equal(IsOffscreenBehavior.Offscreen, AutomationProperties.GetIsOffscreenBehavior(separator));
            });
        }

        [Fact]
        public void ToolbarOverflow_SeparatorsStayGroupedAfterLookReordering()
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.Request);
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook: true, width: 820);
                ToolBar toolbar = view.CaptureToolbar;

                void AssertLook(bool newLook, double width)
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    window.Resources = look;
                    window.UseLayoutRounding = newLook;
                    window.Width = width;
                    PumpToolbarOverflow($"switching to the {newLook} look at {width:F0}px");
                    PumpToolbarOverflow($"settling the {newLook} look at {width:F0}px");
                    ToggleButton more = MoreActions(toolbar);
                    Assert.True(toolbar.HasOverflowItems);
                    Assert.True(more.IsVisible);
                    toolbar.IsOverflowOpen = true;
                    PumpToolbarOverflow($"opening More after switching to the {newLook} look");
                    try
                    {
                        AssertToolbarSeparatorGroups(RenderedToolbarItems(toolbar, overflow: false), "strip", width);
                        AssertOverflowActions(
                            RenderedToolbarItems(toolbar, overflow: true),
                            toolbar.HasOverflowItems,
                            width);
                        foreach (Separator separator in
                            toolbar.Items.OfType<Separator>().Where(
                                    separator => separator.Visibility == Visibility.Visible && separator.IsVisible))
                        {
                            _ = AssertSeparatorAutomation(separator);
                        }
                    }
                    finally
                    {
                        toolbar.IsOverflowOpen = false;
                        PumpToolbarOverflow($"closing More after switching to the {newLook} look");
                    }
                }

                AssertLook(newLook: true, width: 820);
                AssertLook(newLook: false, width: 1740);
                AssertLook(newLook: true, width: 820);
            });
        }

        [Fact]
        public void NewLookToolbarOverflow_ResizeConvergesAndRestoresFullWidthState()
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.Request);
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook: true, width: 2000);

                string AtWidth(double width)
                {
                    int updates = 0;
                    EventHandler handler = (_, _) => updates++;
                    view.LayoutUpdated += handler;
                    try
                    {
                        window.Width = width;
                        PumpToolbarOverflow($"resizing the convergence case to {width:F0}px");
                        Assert.InRange(updates, 0, 16);
                        string first = ToolbarLayoutState(view);
                        int beforeSecond = updates;
                        window.UpdateLayout();
                        Assert.InRange(updates - beforeSecond, 0, 1);
                        Assert.Equal(first, ToolbarLayoutState(view));
                        return first;
                    }
                    finally
                    {
                        view.LayoutUpdated -= handler;
                    }
                }

                string initial = AtWidth(2000);
                for (double width = 1980; width >= 560; width -= 20)
                {
                    _ = AtWidth(width);
                }
                for (double width = 580; width <= 2000; width += 20)
                {
                    _ = AtWidth(width);
                }
                Assert.Equal(initial, AtWidth(2000));
            });
        }

        [Fact]
        public void NewLookToolbarOverflowWrapsStatusesWhenMeasuredWidthsFit()
        {
            Run(window =>
            {
                var capture = NewCapture(DeviceType.XboxConsole);
                capture.Port = 9000;
                CaptureConnectionView view =
                    ShowCapture(window, Context(capture, type: DeviceType.XboxConsole), newLook: true, width: 2000);
                var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
                var statuses = (Grid)view.FindName("ToolbarStatusGroup");
                TextBlock indicator = view.BreakpointStatus;
                ToolBar toolbar = view.CaptureToolbar;
                double chrome = window.ActualWidth - layout.ActualWidth;
                double naturalToolbarWidth = toolbar.DesiredSize.Width;
                double statusExtent = DevicePixelExtent(statuses.DesiredSize.Width, statuses);
                Assert.Equal(Visibility.Collapsed, indicator.Visibility);
                double spareWidth = 2 / VisualTreeHelper.GetDpi(layout).DpiScaleX;
                window.Width = naturalToolbarWidth + statusExtent + chrome + 4;
                WpfTestHost.Pump();
                Assert.False(toolbar.HasOverflowItems);
                Assert.False(layout.IsStatusWrapped);

                capture.QueuePortChange(9001, () => { });
                WpfTestHost.Pump();

                Assert.True(view.DiscardPortButton.IsVisible);
                bool foundOtherwiseFittingOverflow = false;
                for (double extra = 4; extra <= 240; extra += 4)
                {
                    window.Width = naturalToolbarWidth + statusExtent + chrome + extra;
                    WpfTestHost.Pump();
                    if (toolbar.HasOverflowItems &&
                        toolbar.DesiredSize.Width + statusExtent <= layout.ActualWidth - spareWidth)
                    {
                        foundOtherwiseFittingOverflow = true;
                        Assert.True(layout.IsStatusWrapped);
                        break;
                    }
                }
                Assert.True(
                    foundOtherwiseFittingOverflow,
                    "No overflow width had a measured toolbar and statuses that otherwise fit.");
            });
        }

        [Fact]
        public void ToolbarStatusPanel_TracksEqualWidthOverflowInBothDirections()
        {
            Run(window =>
            {
                window.Resources = Look(newLook: true);
                (ToolBar toolbar, Button toggle) = EqualWidthToolbar();
                (ToolbarStatusPanel panel, TextBlock status) = EqualWidthStatusPanel(toolbar);
                WpfTestHost.Show(window, panel);
                WpfTestHost.Pump();
                double toolbarWidth = SizeEqualWidthStatusPanel(panel, toolbar, status, toggle);

                Assert.False(toolbar.HasOverflowItems);
                Assert.False(panel.IsStatusWrapped);

                toggle.Visibility = Visibility.Visible;
                WpfTestHost.Pump();
                WpfTestHost.Pump();
                Assert.Equal(toolbarWidth, toolbar.DesiredSize.Width);
                Assert.True(toolbar.HasOverflowItems);
                Assert.True(panel.IsStatusWrapped);

                toggle.Visibility = Visibility.Collapsed;
                WpfTestHost.Pump();
                WpfTestHost.Pump();
                Assert.Equal(toolbarWidth, toolbar.DesiredSize.Width);
                Assert.False(toolbar.HasOverflowItems);
                Assert.False(panel.IsStatusWrapped);
            });
        }

        [Fact]
        public void ToolbarStatusPanel_RebindsWhenToolbarIsReplaced()
        {
            Run(window =>
            {
                window.Resources = Look(newLook: true);
                (ToolBar oldToolbar, Button oldToggle) = EqualWidthToolbar();
                (ToolBar newToolbar, Button newToggle) = EqualWidthToolbar();
                (ToolbarStatusPanel panel, TextBlock status) = EqualWidthStatusPanel(oldToolbar);
                var oldHost = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                var root = new StackPanel();
                root.Children.Add(panel);
                root.Children.Add(oldHost);
                WpfTestHost.Show(window, root);
                WpfTestHost.Pump();

                panel.Children.RemoveAt(0);
                panel.Children.Insert(0, newToolbar);
                Assert.Equal(3, panel.Children.Count);
                WpfTestHost.Pump();
                WpfTestHost.Pump();
                double toolbarWidth = SizeEqualWidthStatusPanel(panel, newToolbar, status, newToggle);
                Assert.False(newToolbar.HasOverflowItems);
                Assert.False(panel.IsStatusWrapped);

                oldHost.Child = oldToolbar;
                WpfTestHost.Pump();
                double oldToolbarWidth = oldToolbar.DesiredSize.Width;
                const double oldToolbarHeadroom = 8;
                Assert.True(oldToolbarHeadroom < oldToggle.Width);
                oldHost.Width = oldToolbarWidth + oldToolbarHeadroom;
                WpfTestHost.Pump();
                Assert.False(oldToolbar.HasOverflowItems);
                oldToggle.Visibility = Visibility.Visible;
                WpfTestHost.Pump();
                WpfTestHost.Pump();
                Assert.True(oldToolbar.HasOverflowItems);
                Assert.Equal(oldToolbarWidth, oldToolbar.DesiredSize.Width);
                Assert.False(newToolbar.HasOverflowItems);
                Assert.False(panel.IsStatusWrapped);

                newToggle.Visibility = Visibility.Visible;
                WpfTestHost.Pump();
                WpfTestHost.Pump();
                Assert.Equal(toolbarWidth, newToolbar.DesiredSize.Width);
                Assert.True(newToolbar.HasOverflowItems);
                Assert.True(panel.IsStatusWrapped);

                newToggle.Visibility = Visibility.Collapsed;
                WpfTestHost.Pump();
                WpfTestHost.Pump();
                Assert.Equal(toolbarWidth, newToolbar.DesiredSize.Width);
                Assert.False(newToolbar.HasOverflowItems);
                Assert.False(panel.IsStatusWrapped);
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
                DeviceType type = xbox ? DeviceType.XboxConsole : DeviceType.GenericProxyDevice;
                var capture = NewCapture(type);
                TestCaptureContext context = Context(capture, type: type);
                if (!xbox)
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

                InputDevice used = WpfTestHost.UseLast(Keyboard.PrimaryDevice);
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

                    WpfTestHost.UseLast(Keyboard.PrimaryDevice);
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
                    WpfTestHost.UseLast(used);
                    toolbar.IsOverflowOpen = false;
                    WpfTestHost.Pump();
                }
            });
        }

        [Fact]
        public void OriginalLookOverflowKeepsMenuAndFocusWhenIndicatorChanges()
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook: false, width: 1280);
                ToolBar toolbar = view.CaptureToolbar;
                ToggleButton more = MoreActions(toolbar);
                for (double width = window.Width;
                    !ToolBar.GetIsOverflowItem(view.ToolbarAutoScroll) && width > 400;
                    width -= 20)
                {
                    window.Width = width - 20;
                    WpfTestHost.Pump();
                }
                Assert.True(ToolBar.GetIsOverflowItem(view.ToolbarAutoScroll));
                toolbar.IsOverflowOpen = true;
                WpfTestHost.Pump();
                Assert.True(view.ToolbarAutoScrollButton.Focus());

                using var run = new TestRun(capture, BreakpointStage.Request);
                _ = run.Pause(1);
                WpfTestHost.Pump();

                Assert.True(toolbar.IsOverflowOpen);
                Assert.True(view.ToolbarAutoScrollButton.IsKeyboardFocused);
                Assert.True(more.IsVisible);
                Rect bounds = Bounds(more, toolbar);
                Assert.True(bounds.Left >= 0 && bounds.Right <= toolbar.ActualWidth + 1);
            });
        }

        [Fact]
        public void NewLookToolbar_OverflowKeepsEveryActionAccessible()
        {
            Run(window =>
            {
                var capture = NewCapture(DeviceType.XboxConsole);
                capture.Port = 9000;
                capture.QueuePortChange(9001, () => { });
                capture.SetGatewayConfiguration(GatewayConfiguration("http://127.0.0.1:18080"));
                Assert.True(capture.Shaping.Apply(NetworkShapingProfile.Preset("avg")));
                CaptureConnectionView view =
                    ShowCapture(
                        window,
                        Context(capture, type: DeviceType.XboxConsole),
                        newLook: true,
                        width: 700,
                        textScale: 2.25);
                ToolBar toolbar = view.CaptureToolbar;
                ToggleButton more = MoreActions(toolbar);

                Assert.True(toolbar.HasOverflowItems);
                Assert.True(more.IsVisible);
                Rect moreBounds = Bounds(more, toolbar);
                Assert.True(
                    moreBounds.Left >= 0 && moreBounds.Right <= toolbar.ActualWidth + 1,
                    "The More actions button is outside the toolbar.");
                Assert.True(ToolBar.GetIsOverflowItem(view.GatewayButton));

                toolbar.IsOverflowOpen = true;
                WpfTestHost.Pump();
                ButtonBase[] overflowed =
                    toolbar.Items.OfType<ButtonBase>().Where(ToolBar.GetIsOverflowItem).Where(
                            action => action.Visibility == Visibility.Visible)
                        .ToArray();
                Assert.NotEmpty(overflowed);
                Assert.All(overflowed, action =>
                {
                    Assert.True(action.IsVisible);
                });
                Assert.True(view.GatewayButton.IsVisible);
                Assert.True(view.GatewayButton.IsEnabled);
                Assert.True(view.GatewayButton.IsHitTestVisible);
                Assert.NotNull(
                    view.GatewayButton.InputHitTest(
                        new Point(view.GatewayButton.ActualWidth / 2, view.GatewayButton.ActualHeight / 2)));
                AutomationPeer gatewayPeer = UIElementAutomationPeer.CreatePeerForElement(view.GatewayButton);
                Assert.NotNull(gatewayPeer);
                Assert.IsAssignableFrom<IInvokeProvider>(gatewayPeer.GetPattern(PatternInterface.Invoke));
                toolbar.IsOverflowOpen = false;
                WpfTestHost.Pump();

                ButtonBase lastMain =
                    toolbar.Items.OfType<ButtonBase>().Where(
                            action => action.IsVisible && !ToolBar.GetIsOverflowItem(action))
                        .Last();
                Assert.True(lastMain.Focus());
                Assert.True(lastMain.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                Assert.True(more.IsKeyboardFocused);
                Assert.True(more.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                UIElement afterToolbar = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
                Assert.False(
                    toolbar.IsAncestorOf(afterToolbar),
                    $"Tab from More actions stayed inside the toolbar on {afterToolbar}.");
                Assert.True(afterToolbar.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)));
                Assert.True(
                    more.IsKeyboardFocused,
                    $"Shift+Tab from {afterToolbar} goes to {Keyboard.FocusedElement}.");

                InputDevice used = WpfTestHost.UseLast(Keyboard.PrimaryDevice);
                try
                {
                    Press(more, Key.Enter);
                    WpfTestHost.Pump();
                    Assert.True(toolbar.IsOverflowOpen);
                    ButtonBase focused = Assert.IsAssignableFrom<ButtonBase>(Keyboard.FocusedElement);
                    Assert.Same(overflowed[0], focused);
                    Press(focused, Key.Escape);
                    WpfTestHost.Pump();
                    Assert.False(toolbar.IsOverflowOpen);
                    Assert.True(more.IsKeyboardFocused);

                    Press(more, Key.Space);
                    Release(more, Key.Space);
                    WpfTestHost.Pump();
                    Assert.True(toolbar.IsOverflowOpen);
                    Assert.Same(overflowed[0], Assert.IsAssignableFrom<ButtonBase>(Keyboard.FocusedElement));
                }
                finally
                {
                    WpfTestHost.UseLast(used);
                    toolbar.IsOverflowOpen = false;
                    WpfTestHost.Pump();
                }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GatewayToolbarShowsItsStateAccessiblyInBothLooks(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.SetGatewayConfiguration(GatewayConfiguration("https://gateway.example.test:8443"));
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook);
                ToolBar toolbar = view.CaptureToolbar;
                string status = capture.GatewayStatusText;

                Assert.Equal(newLook, view.GatewayStatus.IsVisible);
                Assert.Contains(status, Assert.IsType<string>(view.GatewayButton.ToolTip), StringComparison.Ordinal);
                Assert.Contains(status, AutomationProperties.GetHelpText(view.GatewayButton), StringComparison.Ordinal);
                Assert.True(ToolTipService.GetShowOnDisabled(view.GatewayButton));
                Assert.Equal(OverflowMode.AsNeeded, ToolBar.GetOverflowMode(view.GatewayButton));
                Assert.Equal(toolbar.Items.IndexOf(view.ShapingButton) + 1, toolbar.Items.IndexOf(view.GatewayButton));

                try
                {
                    capture.IsRunning = true;
                    CommandManager.InvalidateRequerySuggested();
                    WpfTestHost.Pump();
                    Assert.False(view.GatewayButton.IsEnabled);
                    Assert.Contains(
                        status,
                        Assert.IsType<string>(view.GatewayButton.ToolTip),
                        StringComparison.Ordinal);
                    Assert.Contains(
                        status,
                        AutomationProperties.GetHelpText(view.GatewayButton),
                        StringComparison.Ordinal);
                }
                finally
                {
                    capture.IsRunning = false;
                }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GatewayToolbarUsesAsNeededOverflowAndKeyboard(bool newLook)
        {
            Run(window =>
            {
                CaptureConnectionView view = ShowCapture(window, Context(NewCapture()), newLook);
                ToolBar toolbar = view.CaptureToolbar;
                if (newLook)
                {
                    Assert.False(ToolBar.GetIsOverflowItem(view.GatewayButton));
                    Assert.True(view.GatewayButton.IsVisible);
                    Assert.True(view.ShapingButton.Focus());
                    Assert.True(view.ShapingButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                    Assert.True(view.GatewayButton.IsKeyboardFocused);
                    return;
                }

                ToggleButton more = MoreActions(toolbar);

                for (double width = 1280; !ToolBar.GetIsOverflowItem(view.GatewayButton) && width > 400; width -= 40)
                {
                    window.Width = width;
                    WpfTestHost.Pump();
                }

                Assert.True(
                    ToolBar.GetIsOverflowItem(view.GatewayButton),
                    "Upstream gateway did not move to More actions.");
                Assert.True(more.IsVisible);
                try
                {
                    toolbar.IsOverflowOpen = true;
                    WpfTestHost.Pump();
                    Assert.True(view.GatewayButton.IsVisible);
                    Assert.True(view.GatewayButton.Focus());
                    Assert.True(view.GatewayButton.IsKeyboardFocused);
                }
                finally
                {
                    toolbar.IsOverflowOpen = false;
                    WpfTestHost.Pump();
                }

                window.Width = 1920;
                WpfTestHost.Pump();
                WpfTestHost.Pump();
                Assert.False(ToolBar.GetIsOverflowItem(view.GatewayButton));
            });
        }

        [Fact]
        public void NewLookGatewayStatusTrimsBeforeActionsOverflow()
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.SetGatewayConfiguration(
                    GatewayConfiguration(
                        "https://" + new string('a', 50) + "." + new string('b', 50) + ".example.test:8443"));
                CaptureConnectionView view = ShowCapture(window, Context(capture), newLook: true, width: 1280);
                TextBlock status = view.GatewayStatus;

                Assert.True(status.IsVisible);
                Assert.Equal(TextTrimming.CharacterEllipsis, status.TextTrimming);
                Assert.False(view.CaptureToolbar.HasOverflowItems);
                Assert.True(status.ActualWidth + 1 < TextWidth(status), "The gateway status did not trim.");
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

        private static FrameworkElement[] RenderedToolbarItems(ToolBar toolbar, bool overflow) =>
            toolbar.Items.OfType<FrameworkElement>().Where(
                    item =>
                        item.Visibility == Visibility.Visible && ToolBar.GetIsOverflowItem(item) == overflow &&
                        item.IsVisible &&
                        item.Opacity > 0 &&
                        (item.ActualWidth > 0 || item.ActualHeight > 0))
                .ToArray();

        private static void AssertToolbarSeparatorGroups(
            IReadOnlyList<FrameworkElement> items,
            string container,
            double width)
        {
            for (int index = 0; index < items.Count; index++)
            {
                if (items[index] is not Separator)
                {
                    continue;
                }
                Assert.True(
                    index > 0 && index < items.Count - 1,
                    $"{container} at {width:F0}px has a separator at its edge.");
                Assert.IsNotType<Separator>(items[index - 1]);
                Assert.IsNotType<Separator>(items[index + 1]);
            }
        }

        private static void AssertOverflowActions(IReadOnlyList<FrameworkElement> items, bool hasOverflow, double width)
        {
            if (hasOverflow)
            {
                Assert.NotEmpty(items);
            }
            foreach (FrameworkElement item in items)
            {
                Assert.IsNotType<Separator>(item);
                Assert.True(item.IsVisible);
                ButtonBase action = item as ButtonBase ?? Assert.Single(Descendants(item).OfType<ButtonBase>());
                Assert.True(action.IsVisible);
                AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(action);
                Assert.NotNull(peer);
                Assert.True(
                    peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider ||
                    peer.GetPattern(PatternInterface.Toggle) is IToggleProvider,
                    $"{action.Name} in More at {width:F0}px has no invoke or toggle pattern.");
            }
        }

        private static bool AssertSeparatorAutomation(Separator separator)
        {
            AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(separator);
            Assert.NotNull(peer);
            bool suppressed = separator.Opacity == 0;
            if (suppressed)
            {
                Assert.False(separator.IsHitTestVisible);
                Assert.Equal(IsOffscreenBehavior.Offscreen, AutomationProperties.GetIsOffscreenBehavior(separator));
                Assert.False(peer.IsContentElement());
                Assert.True(peer.IsOffscreen());
            }
            else
            {
                Assert.Equal(1, separator.Opacity);
                Assert.True(separator.IsHitTestVisible);
                Assert.Equal(IsOffscreenBehavior.Default, AutomationProperties.GetIsOffscreenBehavior(separator));
                Assert.False(peer.IsContentElement());
                Assert.False(peer.IsOffscreen());
            }
            return suppressed;
        }

        private static void PumpToolbarOverflow(string operation)
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            bool timedOut = false;
            var timer = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2),
            };
            EventHandler timeout = (_, _) =>
            {
                timedOut = true;
                frame.Continue = false;
            };
            timer.Tick += timeout;
            DispatcherOperation idle =
                dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
            timer.Start();
            try
            {
                Dispatcher.PushFrame(frame);
            }
            finally
            {
                timer.Stop();
                timer.Tick -= timeout;
                if (idle.Status == DispatcherOperationStatus.Pending)
                {
                    idle.Abort();
                }
            }
            Assert.False(
                timedOut,
                $"Toolbar overflow did not reach dispatcher idle within two seconds while {operation}.");
        }

        private static string ToolbarLayoutState(CaptureConnectionView view)
        {
            ToolBar toolbar = view.CaptureToolbar;
            ToggleButton more = MoreActions(toolbar);
            var layout = (ToolbarStatusPanel)view.FindName("ToolbarStatusLayout");
            Rect moreBounds = Bounds(more, toolbar);
            string items =
                string.Join(
                    "|",
                    toolbar.Items.OfType<FrameworkElement>().Select(
                            (item, index) =>
                                string.Join(
                                    ",",
                                    index,
                                    item.GetType().Name,
                                    item.Visibility,
                                    ToolBar.GetIsOverflowItem(item),
                                    item.IsVisible,
                                    LayoutNumber(item.Opacity),
                                    LayoutNumber(item.DesiredSize.Width),
                                    LayoutNumber(item.ActualWidth))));
            return string.Join(
                ";",
                toolbar.HasOverflowItems,
                more.IsVisible,
                layout.IsStatusWrapped,
                LayoutNumber(toolbar.DesiredSize.Width),
                LayoutNumber(toolbar.ActualWidth),
                LayoutNumber(moreBounds.Left),
                LayoutNumber(moreBounds.Right),
                items);
        }

        private static string LayoutNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        private static (ToolBar Toolbar, Button Toggle) EqualWidthToolbar()
        {
            var toolbar = new ToolBar();
            toolbar.Items.Add(new Button
            {
                Content = "A",
                Width = 100,
            });
            var toggle = new Button
            {
                Content = "B",
                Width = 100,
                Visibility = Visibility.Collapsed,
            };
            toolbar.Items.Add(toggle);
            toolbar.Items.Add(new Button
            {
                Content = "C",
                Width = 100,
            });
            return (toolbar, toggle);
        }

        private static (ToolbarStatusPanel Panel, TextBlock Status) EqualWidthStatusPanel(ToolBar toolbar)
        {
            var status = new TextBlock
            {
                Text = "s",
                Width = 20,
            };
            var panel = new ToolbarStatusPanel
            {
                CanWrap = true,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            panel.Children.Add(toolbar);
            panel.Children.Add(status);
            panel.Children.Add(new TextBlock
            {
                Text = "i",
                Visibility = Visibility.Collapsed,
            });
            return (panel, status);
        }

        private static double SizeEqualWidthStatusPanel(
            ToolbarStatusPanel panel,
            ToolBar toolbar,
            FrameworkElement status,
            Button toggle)
        {
            const double headroom = 8;
            double statusExtent = DevicePixelExtent(status.DesiredSize.Width, status);
            Assert.True(statusExtent + headroom < toggle.Width);
            double toolbarWidth = toolbar.DesiredSize.Width;
            panel.Width = toolbarWidth + statusExtent + headroom;
            WpfTestHost.Pump();
            Assert.Equal(toolbarWidth, toolbar.DesiredSize.Width);
            return toolbarWidth;
        }

        private static ToggleButton MoreActions(ToolBar toolbar) =>
            Assert.IsType<ToggleButton>(toolbar.Template.FindName("OverflowButton", toolbar));

        private static UpstreamGatewayConfiguration
            GatewayConfiguration(string endpoint)
        {
            Assert.True(
                UpstreamGatewayConfiguration.TryCreate(
                    endpoint,
                    GatewayAuthenticationKind.None,
                    null,
                    15,
                    out UpstreamGatewayConfiguration configuration,
                    out GatewayConfigurationFailure failure),
                failure.ToString());
            return configuration;
        }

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
            if (Math.Abs(textScale - 1) > 0.001)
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

        private static TestCaptureContext Context(
            WebServiceDeviceCaptureController capture,
            bool readOnly = false,
            DeviceType type = DeviceType.GenericProxyDevice) => new(capture, "Breakpoints test", readOnly, type);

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

        private static void AssertFiniteCharacterRect(Rect character, string position)
        {
            Assert.False(character.IsEmpty, $"The {position} character rectangle is empty.");
            Assert.True(
                double.IsFinite(character.X) && double.IsFinite(character.Y) && double.IsFinite(character.Width) &&
                double.IsFinite(character.Height),
                $"The {position} character rectangle is not finite: {character}.");
        }

        private static void AssertNoLayoutClipThrough(FrameworkElement element, FrameworkElement ancestor)
        {
            for (DependencyObject current = element; current != null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is FrameworkElement framework)
                {
                    Assert.Null(LayoutInformation.GetLayoutClip(framework));
                }
                if (ReferenceEquals(current, ancestor))
                {
                    return;
                }
            }
            Assert.Fail($"{ancestor.Name} is not an ancestor of {element.Name}.");
        }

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

        private static double DevicePixelExtent(double width, UIElement visual)
        {
            if (width <= 0 || visual.Visibility == Visibility.Collapsed)
            {
                return 0;
            }
            double scale = VisualTreeHelper.GetDpi(visual).DpiScaleX;
            return (Math.Floor(width * scale) + 1) / scale;
        }

        private static double FontSizeWithDeviceFraction(
            TextBlock text,
            double minimumFraction,
            double maximumFraction,
            double maximumAdjustment)
        {
            double scale = VisualTreeHelper.GetDpi(text).DpiScaleX;
            bool Matches(double fontSize)
            {
                double extent = (TextWidth(text, fontSize) + text.Margin.Left + text.Margin.Right) * scale;
                double fraction = extent - Math.Floor(extent);
                return fraction >= minimumFraction && fraction <= maximumFraction;
            }

            for (int step = 0; step <= 100; step++)
            {
                double adjustment = maximumAdjustment * step / 100;
                double smaller = text.FontSize - adjustment;
                if (smaller > 0 && Matches(smaller))
                {
                    return smaller;
                }
                double larger = text.FontSize + adjustment;
                if (step != 0 && Matches(larger))
                {
                    return larger;
                }
            }
            return double.NaN;
        }

        private static double TextWidth(TextBlock text) => TextWidth(text, text.FontSize);

        private static double TextWidth(TextBlock text, double fontSize) =>
            new FormattedText(text.Text, CultureInfo.CurrentUICulture, text.FlowDirection,
                new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), fontSize, Brushes.Black,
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
