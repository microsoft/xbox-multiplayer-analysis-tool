// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture
{
    // View lifetime never revokes an armed run; capture lifetime does.
    public partial class BreakpointsView : UserControl
    {
        public static readonly DependencyProperty PresenterProperty = DependencyProperty.Register(
            nameof(Presenter), typeof(BreakpointsPresenter), typeof(BreakpointsView),
            new PropertyMetadata(null, (view, _) => ((BreakpointsView)view).Attach()));

        private readonly DispatcherTimer _ticks;
        private BreakpointsPresenter _attached;
        private BreakpointPauseRow _selectedBefore;
        private int _selectedIndexBefore = -1;
        private bool _focusWithinBefore;

        public BreakpointsView()
        {
            InitializeComponent();
            SetupHeading.Text = Text("BREAKPOINTS_SETUP_HEADING");
            LocalTestLabel.Text = Text("BREAKPOINTS_LOCAL_TEST");
            LocalTestBox.ToolTip = Text("BREAKPOINTS_LOCAL_TEST_TIP");
            PauseLabel.Text = Text("BREAKPOINTS_PAUSE");
            PauseBox.ToolTip = Text("BREAKPOINTS_PAUSE_TIP");
            StageLabel.Text = Text("BREAKPOINTS_STAGE_LABEL");
            StageBox.Items.Add(Text("BREAKPOINTS_STAGE_OPTION_REQUEST"));
            StageBox.Items.Add(Text("BREAKPOINTS_STAGE_OPTION_ORIGIN"));
            StageBox.Items.Add(Text("BREAKPOINTS_STAGE_OPTION_MOCK"));
            StageBox.Items.Add(Text("BREAKPOINTS_STAGE_OPTION_REQUEST_MOCK"));
            StageBox.Items.Add(Text("BREAKPOINTS_STAGE_OPTION_REQUEST_ORIGIN"));
            StageBox.Items.Add(Text("BREAKPOINTS_STAGE_OPTION_ALL"));
            UrlLabel.Text = Text("BREAKPOINTS_URL_LABEL");
            UrlHint.Text = Text("BREAKPOINTS_URL_HINT");
            MatchModeLabel.Text = Text("BREAKPOINTS_MATCH_MODE_LABEL");
            MatchModeBox.Items.Add(Text("BREAKPOINTS_MATCH_GLOB"));
            MatchModeBox.Items.Add(Text("BREAKPOINTS_MATCH_EXACT"));
            MatchModeBox.Items.Add(Text("BREAKPOINTS_MATCH_CONTAINS"));
            MatchModeBox.Items.Add(Text("BREAKPOINTS_MATCH_NOT"));
            MatchModeBox.Items.Add(Text("BREAKPOINTS_MATCH_REGEX"));
            ComparisonLabel.Text = Text("BREAKPOINTS_COMPARISON_LABEL");
            MatchComparisonBox.Items.Add(Text("BREAKPOINTS_COMPARISON_NATIVE"));
            MatchComparisonBox.Items.Add(Text("BREAKPOINTS_COMPARISON_ORDINAL"));
            MatchComparisonBox.Items.Add(Text("BREAKPOINTS_COMPARISON_IGNORE_CASE"));
            MethodLabel.Text = Text("BREAKPOINTS_METHOD_LABEL");
            PlanStagesLabel.Text = Text("BREAKPOINTS_PLAN_STAGES_LABEL");
            RequestStageBox.Content = Text("BREAKPOINTS_STAGE_REQUEST");
            MockStageBox.Content = Text("BREAKPOINTS_STAGE_MOCK");
            ForwardedStageBox.Content = Text("BREAKPOINTS_STAGE_ORIGIN");
            StatusCodesLabel.Text = Text("BREAKPOINTS_STATUS_CODES_LABEL");
            StatusCodesHint.Text = Text("BREAKPOINTS_STATUS_CODES_HINT");
            AnyHttpOriginLabel.Text = Text("BREAKPOINTS_SCOPE_ANY");
            AnyHttpOriginBox.ToolTip = Text("BREAKPOINTS_SCOPE_HINT");
            ScopeHint.Text = Text("BREAKPOINTS_SCOPE_HINT");
            ApplyButton.Content = Text("BREAKPOINTS_APPLY");
            ApplyButton.ToolTip = Text("BREAKPOINTS_APPLY_TIP");
            RevertButton.Content = Text("BREAKPOINTS_REVERT");
            RevertButton.ToolTip = Text("BREAKPOINTS_REVERT_TIP");
            QueueHeading.Text = Text("BREAKPOINTS_QUEUE_HEADING");
            NumberColumn.Header = Text("BREAKPOINTS_COLUMN_NUMBER");
            StageColumn.Header = Text("BREAKPOINTS_COLUMN_STAGE");
            MethodColumn.Header = Text("BREAKPOINTS_COLUMN_METHOD");
            BodyColumn.Header = Text("BREAKPOINTS_COLUMN_BODY");
            TimeLeftColumn.Header = Text("BREAKPOINTS_COLUMN_TIME_LEFT");
            AutomationProperties.SetName(PauseGrid, Text("BREAKPOINTS_GRID_NAME"));
            ResumeButton.Content = Text("BREAKPOINTS_RESUME");
            AbortButton.Content = Text("BREAKPOINTS_ABORT");
            ResumeAllButton.ToolTip = Text("BREAKPOINTS_RESUME_ALL_TIP");
            AbortAllButton.ToolTip = Text("BREAKPOINTS_ABORT_ALL_TIP");
            ShowRequestButton.Content = Text("BREAKPOINTS_SHOW_REQUEST");
            _ticks = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _ticks.Tick += Ticks_Tick;
            UpdateButtons();
        }

        public BreakpointsPresenter Presenter
        {
            get => (BreakpointsPresenter)GetValue(PresenterProperty);
            set => SetValue(PresenterProperty, value);
        }

        internal Func<BreakpointPauseRow, string> ShowRequest { get; set; }

        // Subscribe only while loaded so the presenter cannot retain a closed view.
        private void Attach()
        {
            BreakpointsPresenter presenter = IsLoaded ? Presenter : null;
            if (ReferenceEquals(presenter, _attached))
            {
                return;
            }
            if (_attached != null)
            {
                _attached.Reconciling -= Presenter_Reconciling;
                _attached.Reconciled -= Presenter_Reconciled;
                _attached.Noticed -= Presenter_Noticed;
                _attached.PropertyChanged -= Presenter_PropertyChanged;
            }
            _attached = presenter;
            _selectedBefore = null;
            NoticeText.Text = string.Empty;
            if (presenter != null)
            {
                presenter.Reconciling += Presenter_Reconciling;
                presenter.Reconciled += Presenter_Reconciled;
                presenter.Noticed += Presenter_Noticed;
                presenter.PropertyChanged += Presenter_PropertyChanged;
                presenter.RefreshSafely();
                presenter.Tick();

                Presenter_Noticed();
            }
            UpdateTimer();
            UpdateButtons();
        }

        private void View_Loaded(object sender, RoutedEventArgs e) => Attach();

        private void View_Unloaded(object sender, RoutedEventArgs e) => Attach();

        private void Presenter_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateButtons();

        private void Presenter_Noticed()
        {
            if (_attached?.TakeNotice() is string notice)
            {
                Notice(notice);
            }
        }

        private void Presenter_Reconciling()
        {
            _selectedBefore = PauseGrid.SelectedItem as BreakpointPauseRow;
            _selectedIndexBefore = PauseGrid.SelectedIndex;
            _focusWithinBefore = IsKeyboardFocusWithin;
        }

        // Preserve selection and keyboard focus when a pause row leaves.
        private void Presenter_Reconciled()
        {
            BreakpointsPresenter presenter = _attached;
            if (presenter != null && _selectedBefore != null && !presenter.Rows.Contains(_selectedBefore) &&
                presenter.Rows.Count > 0)
            {
                PauseGrid.SelectedIndex = Math.Clamp(_selectedIndexBefore, 0, presenter.Rows.Count - 1);
            }
            UpdateButtons();
            UpdateTimer();
            if (_focusWithinBefore && !HoldsUsableFocus())
            {
                FocusSelection();
            }
            _selectedBefore = null;
            _focusWithinBefore = false;
        }

        private bool HoldsUsableFocus() =>
            Keyboard.FocusedElement is UIElement focused && focused.IsEnabled && focused.IsVisible && IsAncestorOf(focused);

        private void FocusSelection()
        {
            if (PauseGrid.SelectedItem is BreakpointPauseRow row)
            {
                PauseGrid.ScrollIntoView(row);
                PauseGrid.UpdateLayout();
                PauseGrid.CurrentCell = new DataGridCellInfo(row, PauseGrid.Columns[0]);
                if (PauseGrid.Columns[0].GetCellContent(row)?.Parent is DataGridCell cell && cell.Focus())
                {
                    return;
                }
            }
            PauseGrid.Focus();
        }

        private void UpdateTimer() => _ticks.IsEnabled = _attached != null && _attached.Rows.Count > 0;

        private void Ticks_Tick(object sender, EventArgs e) => _attached?.Tick();

        private void UpdateButtons()
        {
            var row = PauseGrid.SelectedItem as BreakpointPauseRow;
            bool decidable = row != null && _attached != null && _attached.IsArmed;
            ResumeButton.IsEnabled = decidable;
            AbortButton.IsEnabled = decidable;
            ShowRequestButton.IsEnabled = row != null && ShowRequest != null;
            BreakpointStage stage = row?.Stage ?? _attached?.RunStage ?? BreakpointStage.Request;
            ResumeButton.ToolTip = Text(stage == BreakpointStage.Request
                ? "BREAKPOINTS_RESUME_REQUEST_TIP"
                : "BREAKPOINTS_RESUME_RESPONSE_TIP");
            AbortButton.ToolTip = Text(stage switch
            {
                BreakpointStage.OriginResponse => "BREAKPOINTS_ABORT_ORIGIN_TIP",
                BreakpointStage.MockResponse => "BREAKPOINTS_ABORT_MOCK_TIP",
                _ => "BREAKPOINTS_ABORT_REQUEST_TIP",
            });
            ShowRequestButton.ToolTip = Text(stage == BreakpointStage.Request
                ? "BREAKPOINTS_SHOW_REQUEST_TIP"
                : "BREAKPOINTS_SHOW_RESPONSE_STAGE_TIP");
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (_attached == null)
            {
                return;
            }
            bool hadFocus = ApplyButton.IsKeyboardFocusWithin;
            (BreakpointApplyOutcome outcome, string message) = _attached.Apply();
            if (message != null)
            {
                Notice(message);
            }
            if (outcome == BreakpointApplyOutcome.UrlRefused)
            {
                UrlBox.Focus();
                UrlBox.SelectAll();
                return;
            }
            KeepFocus(ApplyButton, hadFocus);
        }

        private void Revert_Click(object sender, RoutedEventArgs e)
        {
            if (_attached == null)
            {
                return;
            }
            bool hadFocus = RevertButton.IsKeyboardFocusWithin;
            _attached.Revert();
            Notice(Text("BREAKPOINTS_REVERTED"));
            KeepFocus(RevertButton, hadFocus);
        }

        // Apply or Revert may disable its own button; then move focus to the first setup control.
        private void KeepFocus(Button button, bool hadFocus)
        {
            if (!hadFocus || (button.IsEnabled && button.IsKeyboardFocusWithin))
            {
                return;
            }
            foreach (Control control in new Control[]
            {
                PauseBox,
                LocalTestBox,
                StageBox,
                UrlBox,
                MatchModeBox,
                MatchComparisonBox,
                MethodBox,
                StatusFilterBox,
                AnyHttpOriginBox,
            })
            {
                if (control.IsEnabled && control.Focus())
                {
                    return;
                }
            }
        }

        private void Resume_Click(object sender, RoutedEventArgs e) => Decide(resume: true);

        private void Abort_Click(object sender, RoutedEventArgs e) => Decide(resume: false);

        private void ResumeAll_Click(object sender, RoutedEventArgs e) => DecideAll(resume: true);

        private void AbortAll_Click(object sender, RoutedEventArgs e) => DecideAll(resume: false);

        private void Decide(bool resume)
        {
            if (_attached != null && PauseGrid.SelectedItem is BreakpointPauseRow row)
            {
                Notice(_attached.Decide(row, resume));
            }
        }

        private void DecideAll(bool resume)
        {
            if (_attached != null)
            {
                Notice(_attached.DecideAll(resume));
            }
        }

        private void ShowRequest_Click(object sender, RoutedEventArgs e)
        {
            if (PauseGrid.SelectedItem is BreakpointPauseRow row && ShowRequest?.Invoke(row) is string refusal)
            {
                Notice(refusal);
            }
        }

        private void PauseGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

        // Accessible names omit the per-second countdown.
        private void PauseGrid_LoadingRow(object sender, DataGridRowEventArgs e)
        {
            if (e.Row.Item is BreakpointPauseRow row)
            {
                AutomationProperties.SetName(e.Row, row.Description);
            }
            else
            {
                e.Row.ClearValue(AutomationProperties.NameProperty);
            }
        }

        private void PauseGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Handled)
            {
                return;
            }
            e.Handled = true;
            Scroller.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = MouseWheelEvent,
                Source = sender,
            });
        }

        // Force live-region announcement when text repeats.
        private void Notice(string text)
        {
            NoticeText.Text = string.Empty;
            NoticeText.Text = text;
        }

        private static string Text(string key) => Localization.GetLocalizedString(key);
    }
}
