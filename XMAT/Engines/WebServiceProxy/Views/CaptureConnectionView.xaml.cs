// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations;
using XMAT.Operations.AutoResponder;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    /// <summary>
    /// Interaction logic for CaptureConnectionView.xaml
    /// </summary>
    public partial class CaptureConnectionView : UserControl
    {
        private static readonly TimeSpan StopDialogDelay =
            TimeSpan.FromMilliseconds(500);
        // Typing in the process filter editor applies it after this pause; Enter and Apply apply it at once.
        private static readonly TimeSpan ProcessEditDelay =
            TimeSpan.FromMilliseconds(250);
        // A capture tab shows one device; the shared selection counts its sessions under this ordinal id.
        private static readonly string ProcessSessionsDeviceId = CaptureDeviceIds.Ordinal(0);
        private bool _notAtBottom;
        private readonly Predicate<object> _connectionFilter;
        private readonly HashSet<ProxyConnectionModel> _observedConnections = new(ReferenceEqualityComparer.Instance);
        private readonly CaptureFilterIndex _statusValues = new();
        private readonly CaptureFilterIndex _hostValues = new();
        private readonly CaptureFilterIndex _methodValues = new();
        // For each observed row: whether the process filter shows it and whether it has a process, decided for the
        // process that the row had then.
        private readonly Dictionary<ProxyConnectionModel, ProcessRow> _processRows = new(ReferenceEqualityComparer.Instance);
        private readonly DispatcherTimer _processEditTimer;
        private WebServiceDeviceCaptureController _attachedController;
        private ProxyConnectionsCollection _attachedConnections;
        // The grid's own view of the attached rows, so its filter and live shaping never reach another view of them.
        private ListCollectionView _connectionsView;
        private INotifyCollectionChanged _attachedGridItems;
        private DispatcherOperation _pendingFilterRefresh;
        private ReplayRecordingTarget _replayTarget;
        private DeferredReplayOutcome _deferredReplayOutcome;

        // The row that the left button went down on, and where, until a drag starts or the button is released.
        private ProxyConnectionModel _dragRow;
        private Point _dragStart;
        // Held multi-selection press: drag keeps the selection; release replays the click onto one row.
        private DataGridCell _collapseCell;
        private ProxyConnectionModel _collapseRow;

        // UI-thread state for the application-wide replay preparation/run.
        private static CancellationTokenSource _reissueCancellation;
        private static ReplayPreparation _reissuePreparation;
        private static bool _reissueCancelledByUser;
        private DispatcherOperation _pendingProcessIndicator;
        private ProcessFilterSpec _processSpec = ProcessFilterSpec.Empty;
        private ProcessFilter _processMatcher;
        private long _processIncluded;
        private long _processUnknown;
        private bool _showingProcessSpec;
        // While a deletion removes rows and restores the selection, neither Auto Scroll nor a change of the capture's selected
        // row scrolls the grid; the restored row is scrolled into view once.
        private bool _deleting;

        [Flags]
        private enum ProcessRowState : byte
        {
            None = 0,
            Included = 1,
            Unknown = 2,
        }

        private readonly record struct ProcessRow(ProcessRowState State, ClientProcessInfo Process);

        private sealed record ReplayPreparation(
            CaptureConnectionView Source,
            CancellationTokenSource Cancellation);

        private sealed record ReplayOutcomePresentation(
            string Text,
            MessageBoxImage Image);

        private sealed class DeferredReplayOutcome : IDisposable
        {
            private readonly CaptureConnectionView _view;
            private readonly ReplayRecordingTarget _target;
            private readonly Window _owner;
            private readonly ReplayOutcomePresentation _presentation;
            private bool _deliveryPosted;
            private bool _disposed;
            private bool _ownerClosed;

            internal DeferredReplayOutcome(
                CaptureConnectionView view,
                ReplayRecordingTarget target,
                Window owner,
                ReplayOutcomePresentation presentation)
            {
                _view = view;
                _target = target;
                _owner = owner;
                _presentation = presentation;
                PropertyChangedEventManager.AddHandler(
                    target.Lifecycle,
                    LifecycleChanged,
                    nameof(CaptureAppModel.IsClosing));
                PropertyChangedEventManager.AddHandler(
                    target.Lifecycle,
                    LifecycleChanged,
                    nameof(CaptureAppModel.IsShuttingDown));
                if (owner != null)
                {
                    owner.Closed += Owner_Closed;
                }
            }

            internal void Start() => ReviewLifecycle();

            private void LifecycleChanged(object sender, PropertyChangedEventArgs e) => ReviewLifecycle();

            private void Owner_Closed(object sender, EventArgs e)
            {
                _ownerClosed = true;
                _view.DiscardDeferredReplayOutcome(this);
            }

            private void ReviewLifecycle()
            {
                if (_disposed)
                {
                    return;
                }
                if (_ownerClosed || _target.IsShuttingDown)
                {
                    _view.DiscardDeferredReplayOutcome(this);
                    return;
                }
                if (_target.IsClosing || _deliveryPosted)
                {
                    return;
                }

                _deliveryPosted = true;
                _view.PostDeferredReplayOutcome(this);
            }

            internal void Deliver()
            {
                if (_disposed)
                {
                    return;
                }
                _deliveryPosted = false;
                if (_ownerClosed || _target.IsShuttingDown)
                {
                    _view.DiscardDeferredReplayOutcome(this);
                    return;
                }
                if (_target.IsClosing)
                {
                    return;
                }

                _view.DeliverDeferredReplayOutcome(this, _owner, _presentation);
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                PropertyChangedEventManager.RemoveHandler(
                    _target.Lifecycle,
                    LifecycleChanged,
                    nameof(CaptureAppModel.IsClosing));
                PropertyChangedEventManager.RemoveHandler(
                    _target.Lifecycle,
                    LifecycleChanged,
                    nameof(CaptureAppModel.IsShuttingDown));
                if (_owner != null)
                {
                    _owner.Closed -= Owner_Closed;
                }
            }
        }

        public bool AutoScroll
        {
            get { return (bool)this.GetValue(AutoScrollProperty); }
            set { this.SetValue(AutoScrollProperty, value); }
        }
        public static readonly DependencyProperty AutoScrollProperty =
            DependencyProperty.Register("AutoScroll", typeof(bool), typeof(CaptureConnectionView), new PropertyMetadata(true));

        public static string StartTraceText
        {
            get { return Localization.GetLocalizedString("WEBCAP_START"); }
        }

        public static string StopTraceText
        {
            get { return Localization.GetLocalizedString("WEBCAP_STOP"); }
        }

        public static string StartWithBreakpointsText => Localization.GetLocalizedString("WEBCAP_START_BREAKPOINTS");

        public static string BreakpointsTitleText => Localization.GetLocalizedString("BREAKPOINTS_TITLE");

        private static readonly DependencyPropertyKey BreakpointsPropertyKey = DependencyProperty.RegisterReadOnly(
            nameof(Breakpoints), typeof(BreakpointsPresenter), typeof(CaptureConnectionView), new PropertyMetadata(null));

        public static readonly DependencyProperty BreakpointsProperty = BreakpointsPropertyKey.DependencyProperty;

        public BreakpointsPresenter Breakpoints => (BreakpointsPresenter)GetValue(BreakpointsProperty);

        public static string RequestIdText => Localization.GetLocalizedString("WEBCAP_REQRES_LABEL_REQID");
        public static string RequestTimeText => Localization.GetLocalizedString("WEBCAP_REQRES_LABEL_TIME");
        public static string DurationText => Localization.GetLocalizedString("WEBCAP_REQRES_LABEL_DURATION");

        // The shared selection that picks and counts the rows a new process filter shows; tests substitute it.
        internal Func<FilterCaptureSessionsRequest, CancellationToken, OperationResult<FilterCaptureSessionsResult>>
            ProcessSelection
        { get; set; } = FilterCaptureSessionsOperation.Select;

        // The windows of a deletion; the main window's when null. Tests substitute them.
        internal ICaptureDeleteDialogService DeleteDialogs { get; set; }

        // The sessions that an export from this list covers: the visible ones follow every active filter (the Status, Host
        // and Method checkboxes as exact values, and the process filter); selectedOnly also keeps only the selected rows.
        // A search has no exact form in a selection, so while one is set, the visible rows are named one by one.
        internal CaptureSelectionSpec ExportSelection(bool selectedOnly) =>
            new(
                _attachedController?.ProcessFilter ?? ProcessFilterSpec.Empty,
                new HostSelection(
                    HostMatchMode.Exact, CheckedValues(HostFilters, _attachedController?.HostFilterList), ImmutableArray<string>.Empty),
                CheckedValues(StatusFilters, _attachedController?.StatusFilterList),
                CheckedValues(MethodFilters, _attachedController?.MethodFilterList),
                selectedOnly
                    ? ConnectionList.SelectedItems.OfType<ProxyConnectionModel>().Select(row => row.RowKey).ToImmutableHashSet()
                    : _search.IsActive
                        ? ConnectionList.Items.OfType<ProxyConnectionModel>().Select(row => row.RowKey).ToImmutableHashSet()
                        : null,
                false);

        // The values that an enabled checkbox filter shows: like CaptureFilterIndex, the first item of a value decides.
        private static ImmutableArray<string>? CheckedValues(CheckBoxFilters filter, IEnumerable<CheckedListItem> items) =>
            filter.IsFilterEnabled
                ? (items ?? Enumerable.Empty<CheckedListItem>())
                    .GroupBy(item => item.Text ?? string.Empty, StringComparer.Ordinal)
                    .Where(values => values.First().IsChecked)
                    .Select(values => values.Key)
                    .ToImmutableArray()
                : null;

        public CaptureConnectionView()
        {
            _connectionFilter = IncludeConnection;
            InitializeComponent();
            ManagedReplayRoutes = CaptureAppModel.AppModel.ManagedReplayRoutes;
            _processEditTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = ProcessEditDelay
            };
            _processEditTimer.Tick += ProcessEditTimer_Tick;
            ProcessIncludeText.TextChanged += ProcessFilterText_TextChanged;
            ProcessExcludeText.TextChanged += ProcessFilterText_TextChanged;
            ProcessIncludeText.KeyDown += ProcessFilterText_KeyDown;
            ProcessExcludeText.KeyDown += ProcessFilterText_KeyDown;
            // The open popup closes on any click outside it, so the button that opens it ignores clicks meanwhile.
            ProcessFilterPopup.Opened += (_, _) => ProcessFilterButton.IsHitTestVisible = false;
            ProcessFilterPopup.Closed += (_, _) => ProcessFilterButton.IsHitTestVisible = true;
            TimelineView.OffersProcessFilterItems = true;
            PropertyChangedEventManager.AddHandler(LookState.Current, LookState_Changed, nameof(LookState.IsNewLook));

            EditAndResendMenuItem.Header = Localization.GetLocalizedString("COMPOSER_TITLE");
            EnableButton.Content = Localization.GetLocalizedString("WEBCAP_ENABLE");
            DisableButton.Content = Localization.GetLocalizedString("WEBCAP_DISABLE");
            DiscardPortButton.Content = Localization.GetLocalizedString("PROXY_PORT_DISCARD");
            CancelPortButton.Content = Localization.GetLocalizedString("PROXY_PORT_CANCEL_APPLY");
            CheckButton.Content = Localization.GetLocalizedString("WEBCAP_CHECK");
            AnalyzeButton.Content = Localization.GetLocalizedString("WEBCAP_ANALYZE");
            ShapingButton.Content = Localization.GetLocalizedString("SHAPING_TITLE");
            GatewayButton.Content = Localization.GetLocalizedString("GATEWAY_TITLE");
            AnalyzeButton.ToolTip = Localization.GetLocalizedString("ANALYZE_CAPTURE_REQUIRES_STOP_TOOLTIP");
            ClearButton.Content = Localization.GetLocalizedString("WEBCAP_CLEAR");
            ToolbarAutoScrollButton.Content = Localization.GetLocalizedString("WEBCAP_AUTOSCROLL");
            // The original look's toolbar, as it was: the device's setup actions come before Start Capture, and the
            // dividers after them show while Enable Xbox Proxy or Disable Xbox Proxy does, so none follows Proxy Setup
            // Details.
            LookToolbar.Arrange(CaptureToolbar,
                EnableButton, LookToolbar.Divider(EnableButton), DisableButton, LookToolbar.Divider(DisableButton),
                CheckButton, LookToolbar.Divider(DisableButton), StartButton, LookToolbar.Divider(), DiscardPortButton,
                CancelPortButton, ShapingButton, GatewayButton, AnalyzeButton, LookToolbar.Divider(), ClearButton, LookToolbar.Divider(),
                ToolbarAutoScroll);
            FiltersText.Text = Localization.GetLocalizedString("GENERIC_FILTERS");

            StatusFilters.FilterDesc = Localization.GetLocalizedString("WEBCAP_FILTER_STATUS");
            HostFilters.FilterDesc = Localization.GetLocalizedString("WEBCAP_FILTER_HOST");
            MethodFilters.FilterDesc = Localization.GetLocalizedString("WEBCAP_FILTER_METHOD");
            ProcessFilterButton.Content = Localization.GetLocalizedString("WEBCAP_FILTER_PROCESS");
            ProcessIncludeLabel.Text = Localization.GetLocalizedString("PROCESS_FILTER_INCLUDE_LABEL");
            ProcessExcludeLabel.Text = Localization.GetLocalizedString("PROCESS_FILTER_EXCLUDE_LABEL");
            ProcessFilterHelp.Text = Localization.GetLocalizedString("PROCESS_FILTER_HELP");
            HideSvchostButton.Content = Localization.GetLocalizedString("PROCESS_FILTER_HIDE_SVCHOST");
            ApplyProcessFilterButton.Content = Localization.GetLocalizedString("PROCESS_FILTER_APPLY");
            ShowAllProcessesButton.Content = Localization.GetLocalizedString("PROCESS_FILTER_SHOW_ALL");

            ReqestResponseTab.Header = Localization.GetLocalizedString("WEBCAP_REQRES_TAB");
            AutoResponderTab.Header = Localization.GetLocalizedString("AUTORESPONDER_TITLE");
            ScriptEditorTab.Header = Localization.GetLocalizedString("WEBCAP_EDITOR_TAB");
            BreakpointsEditor.ShowRequest = ShowPausedRequest;

            RequestViewControl.Title = Localization.GetLocalizedString("WEBCAP_REQRES_TITLE_REQUEST");
            ResponseViewControl.Title = Localization.GetLocalizedString("WEBCAP_REQRES_TITLE_RESPONSE");

            ReplayOfLabel.Text = Localization.GetLocalizedString("REPLAY_OF_LABEL");
            ViewVerifyDiffButton.Content = Localization.GetLocalizedString("VERIFY_DIFF_VIEW");

            ConnectionList.Columns[0].Header = Localization.GetLocalizedString("WEBCAP_HEADER_NUMBER");
            ConnectionList.Columns[1].Header = Localization.GetLocalizedString("WEBCAP_HEADER_STATUS");
            ConnectionList.Columns[2].Header = Localization.GetLocalizedString("WEBCAP_HEADER_METHOD");
            ConnectionList.Columns[3].Header = Localization.GetLocalizedString("WEBCAP_HEADER_SCHEME");
            ConnectionList.Columns[4].Header = Localization.GetLocalizedString("WEBCAP_HEADER_HOST");
            ConnectionList.Columns[5].Header = Localization.GetLocalizedString("WEBCAP_HEADER_PROCESS");
            ConnectionList.Columns[6].Header = Localization.GetLocalizedString("WEBCAP_HEADER_EGRESS");
            ConnectionList.Columns[7].Header = Localization.GetLocalizedString("WEBCAP_HEADER_PATH");
            DataGridColumnInfo.SetDescription(ConnectionList.Columns[0], Localization.GetLocalizedString("A11Y_COLUMN_REQUEST_NUMBER"));
            ColumnSummary.SetSource(ConnectionList, this);

            AutomationProperties.SetName(ConnectionList, Localization.GetLocalizedString("A11Y_SESSIONS_TABLE"));
            AutomationProperties.SetName(TimelineSplitter, Localization.GetLocalizedString("A11Y_SPLITTER_TIMELINE"));
            AutomationProperties.SetName(InspectorSplitter, Localization.GetLocalizedString("A11Y_SPLITTER_INSPECTOR"));
            AutomationProperties.SetName(RequestResponseSplitter, Localization.GetLocalizedString("A11Y_SPLITTER_REQUEST_RESPONSE"));

            // The process filter popup takes focus when it opens and keeps Tab inside it; Esc closes it and returns
            // to the Process button.
            ProcessFilterPopup.Opened += (_, _) =>
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => ProcessIncludeText.Focus()));
            ProcessFilterPopup.PreviewKeyDown += ProcessFilterPopup_PreviewKeyDown;
            ProcessFilterPopup.Closed += (_, _) => ReturnFocusFromProcessFilter();
            InitializeReplayKeys();
        }

        private void EditAndResend_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = RequestReplayDraft.CanReplay(e.Parameter as ProxyConnectionModel);
            e.Handled = true;
        }

        private void EditAndResend_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!RequestReplayDraft.CanReplay(e.Parameter as ProxyConnectionModel))
                return;
            if (RefusesStoredText(Window.GetWindow(this), new[] { (ProxyConnectionModel)e.Parameter }))
            {
                e.Handled = true;
                return;
            }

            try
            {
                var composer = new RequestComposerWindow(
                    (ProxyConnectionModel)e.Parameter,
                    recording: ReplayTarget,
                    sourceName: SourceName,
                    managedReplayRoutes: ManagedReplayRoutes)
                {
                    Owner = Window.GetWindow(this)
                };
                composer.Show();
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
            {
                MessageWindow.Show(Window.GetWindow(this), Localization.GetLocalizedString("COMPOSER_ERROR", exception.Message),
                    Localization.GetLocalizedString("COMPOSER_TITLE"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            e.Handled = true;
        }

        // View verification differences applies to a row that Reissue and verify recorded from a send that it
        // verified, also when the tab did not keep the differences (the window then says so), while it is a row of this
        // view's tab.
        private void ViewVerifyDiff_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = VerifiedRowOfThisTab(e.Parameter, out _) != null;
            e.Handled = true;
        }

        // Opens the recorded verification of the very row that the command names. Nothing is sent or compared again.
        private void ViewVerifyDiff_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            e.Handled = true;
            ProxyConnectionModel row = VerifiedRowOfThisTab(e.Parameter, out WebServiceDeviceCaptureController controller);
            if (row == null)
            {
                return;
            }

            var window = new VerifyDiffWindow(row, controller) { Owner = Window.GetWindow(this) };
            (ShowVerifyDiff ?? (opened => opened.Show()))(window);
        }

        // The command's parameter when it is a row recorded from a verified send and, as this very object, a row of
        // this view's tab, with that tab's controller; otherwise null, as for a copy of such a row or a row of another
        // tab. A row is never found again by its number or its tab's name.
        private ProxyConnectionModel VerifiedRowOfThisTab(object parameter, out WebServiceDeviceCaptureController controller)
        {
            if (parameter is not ProxyConnectionModel { IsVerified: true } row ||
                !TryGetCaptureContext(DataContext, out _, out controller) ||
                !controller.ProxyConnections.Any(shown => ReferenceEquals(shown, row)))
            {
                controller = null;
                return null;
            }

            return row;
        }

        // Shows a verification differences window, by default without blocking XMAT; tests replace it.
        internal Action<VerifyDiffWindow> ShowVerifyDiff { get; set; }

        private void ConnectionList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Right-click need not select a row by default; replay the clicked request, not a previous selection. A row
            // that is already part of the selection keeps the selection, so several rows can be reissued together.
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(ConnectionList, source) is DataGridRow row &&
                !row.IsSelected)
            {
                ConnectionList.SelectedItem = row.Item;
            }
        }

        // File Explorer semantics: drag preserves multi-selection; release without drag selects only the pressed row.
        private void ConnectionList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            ForgetPress();
            DependencyObject source = e.OriginalSource as DependencyObject;
            DataGridRow pressed = source == null ? null : ItemsControl.ContainerFromElement(ConnectionList, source) as DataGridRow;
            ProxyConnectionModel row = pressed?.Item as ProxyConnectionModel;
            _dragRow = row;
            _dragStart = e.GetPosition(ConnectionList);
            DataGridCell cell = row == null ? null : CellOf(source);
            if (cell != null && ReferenceEquals(ItemsControl.ContainerFromElement(ConnectionList, cell), pressed) &&
                pressed is { IsSelected: true } && ConnectionList.SelectedItems.Count > 1 &&
                Keyboard.Modifiers == ModifierKeys.None && e.ClickCount < 2 &&
                Mouse.Capture(ConnectionList, CaptureMode.SubTree))
            {
                // Mouse capture keeps release handling local; synchronization must not cancel the press.
                _collapseCell = cell;
                _collapseRow = row;
                e.Handled = true;
            }
        }

        private void ConnectionList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            DataGridCell cell = _collapseCell;
            ProxyConnectionModel row = _collapseRow;
            _collapseCell = null;
            _collapseRow = null;
            _dragRow = null;
            if (cell == null || Keyboard.Modifiers != ModifierKeys.None || PresentationSource.FromVisual(cell) == null ||
                ItemsControl.ContainerFromElement(ConnectionList, cell) is not DataGridRow { Item: var shown } ||
                !ReferenceEquals(shown, row))
                return;

            // Replay the held press through the cell so DataGrid restores normal selection/focus behavior.
            cell.RaiseEvent(new MouseButtonEventArgs(e.MouseDevice, e.Timestamp, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
            });
        }

        private void ConnectionList_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, ConnectionList))
            {
                _collapseCell = null;
                _collapseRow = null;
                _dragRow = null;
            }
        }

        private void ForgetPress()
        {
            bool held = _collapseCell != null;
            _collapseCell = null;
            _collapseRow = null;
            _dragRow = null;
            if (held && Mouse.Captured == ConnectionList)
                ConnectionList.ReleaseMouseCapture();
        }

        private static DataGridCell CellOf(DependencyObject element)
        {
            for (; element != null; element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element))
            {
                if (element is DataGridCell cell)
                    return cell;
            }

            return null;
        }

        private void ConnectionList_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragRow == null)
                return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                ForgetPress();
                return;
            }

            if (!IsPastDragThreshold(e.GetPosition(ConnectionList) - _dragStart))
                return;
            ProxyConnectionModel row = _dragRow;
            ForgetPress();
            using SessionDrag drag = BeginRowDrag(row);
            if (drag != null)
            {
                DragDrop.DoDragDrop(ConnectionList, drag.Data, DragDropEffects.Copy);
            }
        }

        // Whether the mouse has moved far enough with its button down to start a drag.
        internal static bool IsPastDragThreshold(Vector moved) =>
            Math.Abs(moved.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(moved.Y) >= SystemParameters.MinimumVerticalDragDistance;

        // One drag owns opaque loan IDs until disposal.
        internal sealed class SessionDrag : IDisposable
        {
            private readonly ComposerSessionDragToken _composer;
            private readonly AutoResponderSessionDragToken _responder;

            internal SessionDrag(ComposerSessionDragToken composer, AutoResponderSessionDragToken responder)
            {
                _composer = composer;
                _responder = responder;
                var data = new DataObject();
                if (composer != null)
                    data.SetData(ComposerSessionDrag.Format, composer.Id, false);
                if (responder != null)
                    data.SetData(AutoResponderSessionDrag.Format, responder.Id, false);
                Data = data;
            }

            internal IDataObject Data { get; }

            public void Dispose()
            {
                _composer?.Dispose();
                _responder?.Dispose();
            }
        }

        // One drag may lend a composer row and an AutoResponder batch/refusal; dispose it when the drag ends.
        internal SessionDrag BeginRowDrag(ProxyConnectionModel row)
        {
            ComposerSessionDragToken composer = BeginSessionDrag(row);
            AutoResponderSessionDragToken responder;
            try
            {
                IReadOnlyList<ProxyConnectionModel> sessions = SessionsFor(row);
                responder = row != null && sessions == null
                    ? AutoResponderSessionDrag.BeginTooMany()
                    : AutoResponderSessionDrag.Begin(sessions);
            }
            catch
            {
                composer?.Dispose();
                throw;
            }

            return composer == null && responder == null ? null : new SessionDrag(composer, responder);
        }

        // Composer drag lends only the pressed replayable row, even within a multi-selection.
        internal ComposerSessionDragToken BeginSessionDrag(ProxyConnectionModel row) =>
            row != null && ConnectionList.SelectedItems.Contains(row)
                ? ComposerSessionDrag.Begin(row, SourceName)
                : null;

        // The rows that a Replay menu item applies to: the selection, in list order, when the clicked row is part of
        // it; otherwise only the clicked row.
        internal IReadOnlyList<ProxyConnectionModel> CapturesFor(DataGridRow row) =>
            row?.Item is ProxyConnectionModel clicked ? SelectionFor(clicked) : Array.Empty<ProxyConnectionModel>();

        // AutoResponder batches follow replay selection and reject oversized selections.
        internal IReadOnlyList<ProxyConnectionModel> SessionsFor(ProxyConnectionModel row) =>
            row == null ? Array.Empty<ProxyConnectionModel>()
            : ConnectionList.SelectedItems.Count > AutoResponderSessionRulesOperation.MaximumSessions &&
                ConnectionList.SelectedItems.Contains(row) ? null
            : SelectionFor(row);

        private IReadOnlyList<ProxyConnectionModel> SelectionFor(ProxyConnectionModel clicked)
        {
            if (ConnectionList.SelectedItems.Count <= 1 || !ConnectionList.SelectedItems.Contains(clicked))
                return new[] { clicked };
            var selected = new HashSet<ProxyConnectionModel>(ConnectionList.SelectedItems.OfType<ProxyConnectionModel>());
            return ConnectionList.Items.OfType<ProxyConnectionModel>().Where(selected.Contains).ToList();
        }

        private static readonly int[] ReissueCounts = { 2, 5, 10, 25, 100 };

        private MenuItem ReissueItem(
            IReadOnlyList<ProxyConnectionModel> captures,
            ManagedReplayRouteSelection route,
            int repeat,
            bool unconditional,
            bool verify,
            string key,
            params object[] args) => new()
        {
            Header = Localization.GetLocalizedString(key, args),
            Command = WebServiceProxyCommands.Reissue,
            CommandTarget = this,
            CommandParameter = new ReissueRequest(
                captures,
                repeat,
                unconditional,
                verify,
                route),
        };

        private MenuItem CreateReplayMenu(IReadOnlyList<ProxyConnectionModel> captures)
        {
            // R shortcuts always select Direct variants.
            void AddVariants(ItemsControl parent, ManagedReplayRouteSelection route)
            {
                MenuItem reissue = ReissueItem(captures, route, 1, false, false, "REPLAY_REISSUE");
                parent.Items.Add(route == null ? WithReplayKey(reissue, ModifierKeys.None) : reissue);
                parent.Items.Add(ReissueItem(captures, route, 1, true, false, "REPLAY_REISSUE_UNCONDITIONALLY"));
                parent.Items.Add(ReissueItem(captures, route, 1, false, true, "REPLAY_REISSUE_VERIFY"));
                var several = new MenuItem { Header = Localization.GetLocalizedString("REPLAY_REISSUE_SEVERAL") };
                foreach (int count in ReissueCounts)
                    several.Items.Add(ReissueItem(captures, route, count, false, false, "REPLAY_REISSUE_TIMES", count));
                parent.Items.Add(route == null ? WithReplayKey(several, ModifierKeys.Shift) : several);
            }

            var menu = new MenuItem { Header = Localization.GetLocalizedString("REPLAY_MENU") };
            AddVariants(menu, route: null);

            var throughCapture = new MenuItem
            {
                Header = Localization.GetLocalizedString("REPLAY_THROUGH_CAPTURE"),
            };
            IReadOnlyList<ManagedReplayRouteChoice> routes;
            try
            {
                routes = ManagedReplayRoutes?.GetRoutes() ?? Array.Empty<ManagedReplayRouteChoice>();
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Managed replay route discovery failed: {exception.GetType().FullName}");
                routes = Array.Empty<ManagedReplayRouteChoice>();
            }

            bool hasEligible = false;
            foreach (ManagedReplayRouteChoice route in routes)
            {
                if (!route.IsEligible)
                {
                    string reason = RouteUnavailableText(route.Availability);
                    var unavailable = new MenuItem
                    {
                        Header = Localization.GetLocalizedString(
                            "REPLAY_ROUTE_UNAVAILABLE_ITEM",
                            route.DisplayName,
                            reason),
                        IsEnabled = false,
                        ToolTip = reason,
                    };
                    ToolTipService.SetShowOnDisabled(unavailable, true);
                    throughCapture.Items.Add(unavailable);
                    continue;
                }

                hasEligible = true;
                ManagedReplayRouteSelection selection = route.ToSelection();
                var destination = new MenuItem
                {
                    Header = RequestComposerWindow.ManagedRouteLabel(selection),
                };
                AddVariants(destination, selection);
                throughCapture.Items.Add(destination);
            }

            if (!hasEligible)
            {
                throughCapture.Items.Insert(0, new MenuItem
                {
                    Header = Localization.GetLocalizedString("REPLAY_NO_ELIGIBLE_CAPTURE"),
                    IsEnabled = false,
                });
            }

            menu.Items.Add(throughCapture);
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = Localization.GetLocalizedString("REPLAY_CANCEL"),
                Command = WebServiceProxyCommands.CancelReissue,
                CommandTarget = this,
            });
            return menu;
        }

        private static string RouteUnavailableText(ManagedReplayRouteAvailability availability) =>
            Localization.GetLocalizedString(availability switch
            {
                ManagedReplayRouteAvailability.IneligibleListener => "REPLAY_ROUTE_INELIGIBLE",
                _ => "REPLAY_ROUTE_UNAVAILABLE",
            });

        // Where this view's replays and composer sends are recorded: by default the application's Replays tab.
        internal ReplayRecordingTarget ReplayTarget
        {
            get => _replayTarget ??= ApplicationReplayTarget(Dispatcher);
            set => _replayTarget = value;
        }

        internal IManagedReplayRouteProvider ManagedReplayRoutes { get; set; }

        // Asks the user to confirm a run (the message) and tells the user how a run went, or why a request is not
        // replayed (the message and its image), with message boxes unless tests replace them.
        internal Func<string, bool> ConfirmReplay { get; set; }

        internal Action<string, MessageBoxImage> ShowReplayMessage { get; set; }

        [TestSeam]
        internal Func<
            ReplaySnapshot,
            ManagedReplayRouteAcquisition,
            CancellationToken,
            Task<OperationResult<ReplayMenuPlan>>> PrepareReplayMenu { get; set; }

        // Test seams.
        [TestSeam]
        internal Func<bool> IsReplayPreparationCurrent { get; set; }

        // A Replay menu run is in progress; one runs at a time. What protects its Replays tab is the capture-data operation
        // that its recording holds (ReplayRecordingTarget).
        internal static bool IsReissueRunning => _reissueCancellation != null;

        // The application's Replays tab, whose rows are added through dispatcher.
        internal static ReplayRecordingTarget ApplicationReplayTarget(Dispatcher dispatcher) =>
            new(CaptureAppModel.AppModel, UiDispatch(dispatcher));

        // Runs an action on dispatcher's thread and waits for it, or not at all once that dispatcher is shutting down, as
        // when XMAT exits: the recorder then counts the send as not recorded instead of waiting for a thread that has gone.
        internal static Action<Action> UiDispatch(Dispatcher dispatcher)
        {
            ArgumentNullException.ThrowIfNull(dispatcher);
            return action =>
            {
                if (dispatcher.HasShutdownStarted)
                {
                    return;
                }

                try
                {
                    dispatcher.Invoke(action);
                }
                catch (OperationCanceledException)
                {
                    // The dispatcher shut down before it ran the action, which then never runs.
                }
            };
        }

        // The name of this view's tab, for where its replays come from.
        private string SourceName => (DataContext as ICaptureDeviceContext)?.DeviceName ?? string.Empty;

        private void Reissue_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = !IsReissueRunning &&
                _reissuePreparation == null &&
                e.Parameter is ReissueRequest request &&
                request.Captures.Any(RequestReplayDraft.CanReplay) &&
                ReplayTarget.CanBegin;
            e.Handled = true;
        }

        private async void Reissue_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            e.Handled = true;
            if (e.Parameter is ReissueRequest request)
            {
                await ReissueFromMenuAsync(request);
            }
        }

        // Preparation holds no recording lease; execution uses the frozen plan and route under target admission.
        internal async Task<ReplayRunResult> ReissueFromMenuAsync(ReissueRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (IsReissueRunning || _reissuePreparation != null)
            {
                return null;
            }

            using var preparation = new CancellationTokenSource();
            var registration = new ReplayPreparation(this, preparation);
            BeginReissuePreparation(registration);
            CommandManager.InvalidateRequerySuggested();
            object sourceContext = DataContext;
            try
            {
                ReplaySnapshot snapshot = ReplaySnapshot.Of(request, SourceName);
                if (snapshot.Captures.Count == 0)
                {
                    return null;
                }

                Window owner = Window.GetWindow(this);
                ManagedReplayRouteAcquisition acquired = null;
                if (request.ManagedRoute != null)
                {
                    try
                    {
                        acquired = ManagedReplayRoutes?.TryAcquire(request.ManagedRoute);
                    }
                    catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                    {
                        PublicUtilities.AppLog(
                            LogLevel.ERROR,
                            $"Managed replay route acquisition failed: {exception.GetType().FullName}");
                    }
                }

                using ManagedReplayRouteAcquisition acquisition = acquired;
                if (request.ManagedRoute != null && acquisition == null)
                {
                    Tell(
                        owner,
                        Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                        MessageBoxImage.Warning);
                    return null;
                }

                if (RefusesStoredText(owner, snapshot.Captures))
                {
                    return null;
                }

                Func<
                    ReplaySnapshot,
                    ManagedReplayRouteAcquisition,
                    CancellationToken,
                    Task<OperationResult<ReplayMenuPlan>>> prepare =
                    PrepareReplayMenu ??
                    ((frozen, route, token) => PreviewReplayMenuAsync(
                        frozen,
                        route,
                        cancellationToken: token));
                OperationResult<ReplayMenuPlan> preview =
                    await prepare(snapshot, acquisition, preparation.Token);
                if (!CanContinueReplayPreparation(sourceContext, preparation.Token))
                {
                    return null;
                }
                if (!preview.Succeeded)
                {
                    Tell(
                        owner,
                        acquisition != null && !acquisition.Lease.IsCurrent
                            ? Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE")
                            : ReplayPlanFailureText(preview),
                        MessageBoxImage.Warning);
                    return null;
                }

                ReplayMenuPlan plan = preview.Value;
                if (plan.NeedsConfirmation)
                {
                    if (!Confirm(owner, ConfirmationMessage(plan)))
                    {
                        return null;
                    }
                    plan.Confirm();
                }

                if (!CanContinueReplayPreparation(sourceContext, preparation.Token))
                {
                    return null;
                }
                if (plan.HasManagedIntent && acquisition?.Lease.IsCurrent != true)
                {
                    Tell(
                        owner,
                        Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                        MessageBoxImage.Warning);
                    return null;
                }

                // Handoff clears the preparation CTS by identity; later source-view lifetime cannot cancel execution.
                EndReissuePreparation(registration);
                CommandManager.InvalidateRequerySuggested();
                ReplayRunResult run = await ReissueAsync(plan, ReplayTarget);
                ShowReplayOutcome(
                    owner,
                    snapshot.Sends,
                    snapshot.Request.Verify,
                    snapshot.Request.ManagedRoute != null,
                    run);
                return run;
            }
            catch (OperationCanceledException) when (preparation.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                EndReissuePreparation(registration);
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private static void BeginReissuePreparation(ReplayPreparation registration)
        {
            _reissuePreparation = registration;
            _reissueCancelledByUser = false;
        }

        private static void EndReissuePreparation(ReplayPreparation registration)
        {
            if (ReferenceEquals(_reissuePreparation, registration))
            {
                _reissuePreparation = null;
            }
        }

        private bool CanContinueReplayPreparation(object sourceContext, CancellationToken cancellationToken) =>
            !cancellationToken.IsCancellationRequested &&
            !ReplayTarget.IsShuttingDown &&
            !ReplayTarget.IsClosing &&
            (IsReplayPreparationCurrent?.Invoke() ??
                (IsLoaded && ReferenceEquals(DataContext, sourceContext)));

        // Consent sees the same fully prepared batch, checks, and lease that execution consumes.
        internal static Task<OperationResult<ReplayMenuPlan>> PreviewReplayMenuAsync(
            ReplaySnapshot snapshot,
            ManagedReplayRouteAcquisition acquisition,
            bool? allowUnsafeMethods = null,
            bool? allowOriginChange = null,
            CancellationToken cancellationToken = default) =>
            Task.Run(
                () => PreviewReplayMenuCoreAsync(
                    snapshot,
                    acquisition,
                    allowUnsafeMethods,
                    allowOriginChange,
                    cancellationToken),
                cancellationToken);

        private static async Task<OperationResult<ReplayMenuPlan>> PreviewReplayMenuCoreAsync(
            ReplaySnapshot snapshot,
            ManagedReplayRouteAcquisition acquisition,
            bool? allowUnsafeMethods = null,
            bool? allowOriginChange = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            OperationDiagnostic destination = ReplayOperation.CheckCaptureDestinations(snapshot.Captures);
            if (destination != null)
            {
                return OperationResult<ReplayMenuPlan>.Failure(
                    OperationOutcome.InvalidInput,
                    destination);
            }

            var operation = new ReplayOperation();
            ReplayTransportOptions transport = acquisition == null
                ? null
                : new ReplayTransportOptions(
                    ReplayHttpVersion.Http11,
                    ManagedRoute: acquisition.Lease);
            var options = new ReplayOptions(
                Repeat: snapshot.Request.Repeat,
                Verify: snapshot.Request.Verify,
                Transport: transport,
                VerifyDiff: snapshot.Request.Verify);
            var edits = new ReplayEdits(Unconditional: snapshot.Request.Unconditional);
            ReplaySource source = ReplaySource.FromCaptures(snapshot.Captures, snapshot.CapturedOrigins);
            OperationResult<ReplayExport> exported = operation.PrepareForExport(
                new ReplayRequest(source, options, edits),
                cancellationToken);
            if (!exported.Succeeded)
            {
                return OperationResult<ReplayMenuPlan>.Failure(
                    exported.Outcome,
                    exported.Diagnostics.ToArray());
            }

            var previews = new List<ReplayPlanPreview>(exported.Value.Items.Count);
            var diagnostics = new List<OperationDiagnostic>(exported.Diagnostics);
            foreach (ReplayExportItem item in exported.Value.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OperationResult<ReplayPlanPreview> itemPreview = operation.Preview(
                    ReplaySource.FromDraft(item.Draft),
                    options,
                    cancellationToken);
                if (!itemPreview.Succeeded)
                {
                    return OperationResult<ReplayMenuPlan>.Failure(
                        itemPreview.Outcome,
                        itemPreview.Diagnostics.ToArray());
                }

                previews.Add(itemPreview.Value);
                diagnostics.AddRange(itemPreview.Diagnostics);
            }

            bool unsafeMethods = previews.Any(item => item.UsesUnsafeMethod);
            bool originChange = previews.Any(item => item.ChangesOrigin);
            bool managed = previews.Any(item => item.UsesManagedProxy);
            ReplayOptions admittedOptions = options with
            {
                AllowUnsafeMethods = allowUnsafeMethods ?? unsafeMethods,
                AllowOriginChange = allowOriginChange ?? originChange,
                AllowManagedProxy = managed,
            };
            ReplayOperation.PreparedRun prepared = await operation.PrepareRunAsync(
                new ReplayRequest(source, admittedOptions, edits),
                cancellationToken);
            if (prepared.Failure != null)
            {
                return OperationResult<ReplayMenuPlan>.Failure(
                    prepared.Failure.Outcome,
                    prepared.Failure.Diagnostics.ToArray());
            }

            diagnostics.AddRange(prepared.Diagnostics);
            return OperationResult<ReplayMenuPlan>.Success(
                new ReplayMenuPlan(snapshot, acquisition?.Route, previews, prepared),
                diagnostics);
        }

        internal static string ConfirmationMessage(ReplayMenuPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            if (!plan.UsesManagedProxy)
            {
                ReplaySnapshot direct = plan.Snapshot;
                bool directRepeated = direct.Request.Repeat != 1;
                if (plan.OriginChangeSends == 0)
                {
                    return directRepeated
                        ? Localization.GetLocalizedString(
                            "REPLAY_CONFIRM_UNSAFE_REPEATED",
                            plan.Sends,
                            direct.Captures.Count,
                            direct.Request.Repeat,
                            plan.UnsafeSends)
                        : Localization.GetLocalizedString("REPLAY_CONFIRM_UNSAFE", plan.Sends, plan.UnsafeSends);
                }

                if (plan.UnsafeSends == 0)
                {
                    return directRepeated
                        ? Localization.GetLocalizedString(
                            "REPLAY_CONFIRM_ORIGIN_REPEATED",
                            plan.Sends,
                            direct.Captures.Count,
                            direct.Request.Repeat,
                            plan.OriginChangeSends)
                        : Localization.GetLocalizedString("REPLAY_CONFIRM_ORIGIN", plan.Sends, plan.OriginChangeSends);
                }

                return directRepeated
                    ? Localization.GetLocalizedString(
                        "REPLAY_CONFIRM_UNSAFE_ORIGIN_REPEATED",
                        plan.Sends,
                        direct.Captures.Count,
                        direct.Request.Repeat,
                        plan.UnsafeSends,
                        plan.OriginChangeSends)
                    : Localization.GetLocalizedString(
                        "REPLAY_CONFIRM_UNSAFE_ORIGIN",
                        plan.Sends,
                        plan.UnsafeSends,
                        plan.OriginChangeSends);
            }

            ReplaySnapshot snapshot = plan.Snapshot;
            bool repeated = snapshot.Request.Repeat != 1;
            string key = (plan.UnsafeSends > 0, plan.OriginChangeSends > 0, repeated) switch
            {
                (false, false, false) => "REPLAY_CONFIRM_MANAGED",
                (false, false, true) => "REPLAY_CONFIRM_MANAGED_REPEATED",
                (true, false, false) => "REPLAY_CONFIRM_MANAGED_UNSAFE",
                (true, false, true) => "REPLAY_CONFIRM_MANAGED_UNSAFE_REPEATED",
                (false, true, false) => "REPLAY_CONFIRM_MANAGED_ORIGIN",
                (false, true, true) => "REPLAY_CONFIRM_MANAGED_ORIGIN_REPEATED",
                (true, true, false) => "REPLAY_CONFIRM_MANAGED_UNSAFE_ORIGIN",
                _ => "REPLAY_CONFIRM_MANAGED_UNSAFE_ORIGIN_REPEATED",
            };
            return repeated
                ? Localization.GetLocalizedString(
                    key,
                    plan.Sends,
                    snapshot.Captures.Count,
                    snapshot.Request.Repeat,
                    plan.UnsafeSends,
                    plan.OriginChangeSends,
                    RequestComposerWindow.ManagedRouteLabel(plan.ManagedRoute))
                : Localization.GetLocalizedString(
                    key,
                    plan.Sends,
                    plan.UnsafeSends,
                    plan.OriginChangeSends,
                    RequestComposerWindow.ManagedRouteLabel(plan.ManagedRoute));
        }

        // Unconfirmed managed plans fail before recorder/sender creation; Busy preserves the current application owner.
        internal static async Task<ReplayRunResult> ReissueAsync(
            ReplayMenuPlan plan,
            ReplayRecordingTarget target,
            Func<ReplaySender> senderFactory = null)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(target);
            if (plan.HasManagedIntent && !plan.Confirmed)
            {
                return new ReplayRunResult(OperationResult<ReplayResult>.Failure(
                    OperationOutcome.InvalidInput,
                    new OperationDiagnostic(
                        ReplayOperation.ManagedRoutePolicyCode,
                        OperationDiagnosticSeverity.Error,
                        ReplayOperation.ManagedRoutePolicyMessage)));
            }
            if (IsReissueRunning)
            {
                return ReplayRunResult.Busy;
            }

            using var cancellation = new CancellationTokenSource();
            using ReplayRecording recording = target.TryBegin(
                cancellation,
                plan.Snapshot.ProvenanceOf,
                show: true,
                managedRoute: plan.ManagedRoute);
            if (recording == null)
            {
                return ReplayRunResult.Busy;
            }

            _reissueCancellation = cancellation;
            _reissueCancelledByUser = false;
            CommandManager.InvalidateRequerySuggested();
            OperationResult<ReplayResult> result;
            try
            {
                var operation = new ReplayOperation();
                if (senderFactory != null)
                {
                    operation.SenderFactory = senderFactory;
                }

                result = await operation.ExecuteAsync(
                    plan.Prepared,
                    recording.Recorder,
                    OperationContext.None,
                    cancellation.Token);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Replay stopped: {exception.GetType().FullName}");
                result = OperationResult<ReplayResult>.Failure(
                    OperationOutcome.Failed,
                    new OperationDiagnostic(
                        "replay.gui.failed", OperationDiagnosticSeverity.Error, "The replay stopped before it completed."));
            }
            finally
            {
                _reissueCancellation = null;
                CommandManager.InvalidateRequerySuggested();
            }

            ReplayRecorder recorder = recording.Recorder;
            bool managedRouteEnded =
                plan.UsesManagedProxy &&
                result.Diagnostics.Any(diagnostic => diagnostic.Code == ReplayOperation.ManagedRouteClosedCode);
            return new ReplayRunResult(
                result,
                Destination: recorder.Destination,
                BodyBudgetBytes: recorder.BodyBudgetBytes,
                Recorded: recorder.Recorded,
                OmittedBodies: recorder.OmittedBodies,
                NotRecorded: recorder.NotRecorded,
                CancelledByUser: _reissueCancelledByUser,
                CancelledByOwner: recording.CancelledByOwner,
                OmittedVerifyDiffs: recorder.OmittedVerifyDiffs,
                VerifyDiffBudgetBytes: recorder.VerifyDiffBudgetBytes,
                ManagedRouteEnded: managedRouteEnded);
        }

        // Focused-test overload; permissions still pass through shared admission.
        internal static async Task<ReplayRunResult> ReissueAsync(
            ReplaySnapshot snapshot,
            bool allowUnsafeMethods,
            ReplayRecordingTarget target,
            Func<ReplaySender> senderFactory = null,
            bool allowOriginChange = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(target);
            OperationResult<ReplayMenuPlan> preview = await PreviewReplayMenuAsync(
                snapshot,
                acquisition: null,
                allowUnsafeMethods: allowUnsafeMethods,
                allowOriginChange: allowOriginChange);
            if (!preview.Succeeded)
            {
                return new ReplayRunResult(OperationResult<ReplayResult>.Failure(
                    preview.Outcome,
                    preview.Diagnostics.ToArray()));
            }

            return await ReissueAsync(preview.Value, target, senderFactory);
        }

        internal static string ReplayPlanFailureText(OperationResult<ReplayMenuPlan> result)
        {
            OperationDiagnostic diagnostic =
                result.Diagnostics.Count > 0 ? result.Diagnostics[0] : null;
            string reason = diagnostic?.Code switch
            {
                ReplayOperation.ManagedRouteInvalidCode => null,
                ReplayOperation.ManagedRouteClosedCode => Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                ReplayOperation.ManagedRouteBusyCode => Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_BUSY"),
                ReplayOperation.ManagedRouteScopeCode => Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_SCOPE"),
                ReplayOperation.ManagedRouteUnsupportedCode => Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNSUPPORTED"),
                ReplayOperation.ManagedRoutePolicyCode => Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_POLICY"),
                ReplayOperation.ManagedRouteLoopCode => Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_LOOP"),
                ReplayOperation.RequestMalformedCode => Localization.GetLocalizedString("REPLAY_DESTINATION_MALFORMED"),
                ReplayDestination.ScopedIpv6Code => Localization.GetLocalizedString("REPLAY_DESTINATION_SCOPED_IPV6"),
                ReplayOperation.StoredTextAmbiguousCode =>
                    RequestComposerWindow.StoredTextRefusalText(ReplayOperation.StoredTextAmbiguousCode),
                _ => diagnostic?.Message ?? Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_FAILED"),
            };
            return diagnostic?.Code switch
            {
                ReplayOperation.ManagedRouteInvalidCode =>
                    Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                ReplayOperation.ManagedRouteClosedCode =>
                    Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                _ => Localization.GetLocalizedString("REPLAY_FAILED", reason),
            };
        }

        private bool Confirm(Window owner, string message) =>
            ConfirmReplay?.Invoke(message) ??
            ShowMessageBox(owner, message, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No,
                labels: new MessageLabels(Localization.GetLocalizedString("REPLAY_CONFIRM_ACTION"), IsDestructive: true)) ==
                MessageBoxResult.Yes;

        // Until the GUI asks for a decision bound to a capture's own file, the requests of an XMAT
        // capture without the text-format marker are neither opened in a composer nor reissued: the user is told, in
        // words that name only a marked copy (replay.capture-text.ambiguous), and nothing is opened, asked or sent. A
        // capture whose source is unknown counts as unmarked. True when refused.
        private bool RefusesStoredText(Window owner, IEnumerable<ProxyConnectionModel> captures)
        {
            if (captures.All(capture => capture.CaptureTextSource?.Semantics == CaptureTextSemantics.Literal))
            {
                return false;
            }

            Tell(
                owner, RequestComposerWindow.StoredTextRefusalText(ReplayOperation.StoredTextAmbiguousCode),
                MessageBoxImage.Warning, Localization.GetLocalizedString("CAPTURE_TEXT_AMBIGUOUS_TITLE"));
            return true;
        }

        private void Tell(Window owner, string message, MessageBoxImage image, string title = null)
        {
            if (ShowReplayMessage != null)
            {
                ShowReplayMessage(message, image);
            }
            else
            {
                ShowMessageBox(owner, message, MessageBoxButton.OK, image, MessageBoxResult.OK, title);
            }
        }

        private static MessageBoxResult ShowMessageBox(
            Window owner, string message, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult,
            string title = null, MessageLabels labels = null)
        {
            title ??= Localization.GetLocalizedString("REPLAY_TITLE");
            return MessageWindow.Show(owner, message, title, buttons, image, defaultResult, labels);
        }

        // Deferred outcome retains no snapshot or lease and is discarded on shutdown/owner close.
        internal void ShowReplayOutcome(
            Window owner,
            long plannedSends,
            bool verify,
            bool managed,
            ReplayRunResult run)
        {
            ArgumentNullException.ThrowIfNull(run);
            ReplayOutcomePresentation presentation =
                FormatReplayOutcome(plannedSends, verify, managed, run);
            if (presentation == null)
            {
                return;
            }

            ReplayRecordingTarget target = ReplayTarget;
            if (target.IsShuttingDown)
            {
                return;
            }
            if (target.IsClosing)
            {
                _deferredReplayOutcome?.Dispose();
                var deferred = new DeferredReplayOutcome(this, target, owner, presentation);
                _deferredReplayOutcome = deferred;
                deferred.Start();
                return;
            }

            Tell(owner, presentation.Text, presentation.Image);
        }

        private static ReplayOutcomePresentation FormatReplayOutcome(
            long plannedSends,
            bool verify,
            bool managed,
            ReplayRunResult run)
        {
            if (run.WasBusy)
            {
                return new(
                    Localization.GetLocalizedString("REPLAY_BUSY"),
                    MessageBoxImage.Information);
            }

            OperationResult<ReplayResult> result = run.Result;
            bool cancelled = result.Outcome == OperationOutcome.Cancelled;
            var lines = new List<string>();
            MessageBoxImage image = MessageBoxImage.Information;
            if (cancelled && run.CancelledByUser)
            {
                // Cancelling does not unsend: the request in flight may have reached the server, and it has no row.
                lines.Add(Localization.GetLocalizedString(
                    "REPLAY_CANCELLED", run.Recorded, plannedSends, run.Destination));
                image = MessageBoxImage.Warning;
            }
            else if (cancelled && run.CancelledByOwner)
            {
                lines.Add(ManagedReplayUi.OwnerCancellationText(
                    run.Recorded,
                    plannedSends,
                    run.Destination));
                image = MessageBoxImage.Warning;
            }
            else if (cancelled && run.ManagedRouteEnded)
            {
                lines.Add(Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"));
                image = MessageBoxImage.Warning;
            }
            else if (cancelled)
            {
                lines.Add(Localization.GetLocalizedString(
                    "REPLAY_CANCELLED_OTHER", run.Recorded, plannedSends, run.Destination));
                image = MessageBoxImage.Warning;
            }
            else if (!result.Succeeded)
            {
                OperationDiagnostic diagnostic =
                    result.Diagnostics.Count > 0 ? result.Diagnostics[0] : null;
                lines.Add(diagnostic?.Code switch
                {
                    ReplayOperation.ManagedRouteInvalidCode =>
                        Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                    ReplayOperation.ManagedRouteClosedCode =>
                        Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_UNAVAILABLE"),
                    ReplayOperation.ManagedRoutePolicyCode =>
                        Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_POLICY"),
                    _ => Localization.GetLocalizedString(
                        "REPLAY_FAILED",
                        diagnostic?.Message ?? string.Empty),
                });
                image = MessageBoxImage.Error;
            }
            else if (verify)
            {
                lines.Add(VerifySummary(result.Value));
                if (managed &&
                    result.Value.Items.FirstOrDefault(
                        item => item.Outcome == ReplayOutcome.Failed) is ReplayItemResult managedFailure)
                {
                    lines.Add(ManagedReplayFailureText(managedFailure));
                }
                if (result.Value.Mismatched > 0)
                {
                    lines.Add(Localization.GetLocalizedString("REPLAY_VERIFY_DIFF_HINT", run.Destination));
                }

                if (result.Value.Mismatched + result.Value.Failed + NotVerified(result.Value) > 0)
                {
                    image = MessageBoxImage.Warning;
                }
            }
            else if (result.Value.Failed > 0)
            {
                lines.Add(Localization.GetLocalizedString(
                    "REPLAY_SOME_FAILED", result.Value.Failed, result.Value.Items.Count, run.Destination));
                if (managed &&
                    result.Value.Items.FirstOrDefault(
                        item => item.Outcome == ReplayOutcome.Failed) is ReplayItemResult managedFailure)
                {
                    lines.Add(ManagedReplayFailureText(managedFailure));
                }
                image = MessageBoxImage.Warning;
            }

            if (run.OmittedBodies > 0)
            {
                lines.Add(Localization.GetLocalizedString(
                    "REPLAY_BODIES_NOT_KEPT", run.OmittedBodies, run.Destination, run.BodyBudgetBytes / (1024 * 1024)));
            }

            if (run.OmittedVerifyDiffs > 0)
            {
                lines.Add(Localization.GetLocalizedString(
                    "REPLAY_DIFFS_NOT_KEPT",
                    run.OmittedVerifyDiffs,
                    run.Destination,
                    run.VerifyDiffBudgetBytes / (1024 * 1024)));
            }

            if (run.NotRecorded > 0)
            {
                lines.Add(Localization.GetLocalizedString("REPLAY_NOT_RECORDED", run.NotRecorded, run.Destination));
            }

            if ((run.OmittedBodies > 0 || run.OmittedVerifyDiffs > 0 || run.NotRecorded > 0) &&
                image == MessageBoxImage.Information)
            {
                image = MessageBoxImage.Warning;
            }

            return lines.Count == 0
                ? null
                : new ReplayOutcomePresentation(string.Join("\n\n", lines), image);
        }

        private void DeliverDeferredReplayOutcome(
            DeferredReplayOutcome deferred,
            Window owner,
            ReplayOutcomePresentation presentation)
        {
            if (!ReferenceEquals(_deferredReplayOutcome, deferred))
            {
                return;
            }
            _deferredReplayOutcome = null;
            deferred.Dispose();
            Tell(owner, presentation.Text, presentation.Image);
        }

        private void PostDeferredReplayOutcome(DeferredReplayOutcome deferred)
        {
            try
            {
                Dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(deferred.Deliver));
            }
            catch (InvalidOperationException)
            {
                DiscardDeferredReplayOutcome(deferred);
            }
        }

        private void DiscardDeferredReplayOutcome(DeferredReplayOutcome deferred)
        {
            if (deferred == null)
            {
                return;
            }
            if (ReferenceEquals(_deferredReplayOutcome, deferred))
            {
                _deferredReplayOutcome = null;
            }
            deferred.Dispose();
        }

        internal static string ManagedReplayFailureText(ReplayItemResult item) =>
            item.Code == ReplayOperation.ManagedRouteBusyCode && item.Redirects > 0
                ? Localization.GetLocalizedString("REPLAY_MANAGED_ROUTE_BUSY_REDIRECT", item.Redirects)
                : Localization.GetLocalizedString(item.Code switch
                {
                    ReplayOperation.ManagedRouteClosedCode => "REPLAY_MANAGED_ROUTE_UNAVAILABLE",
                    ReplayOperation.ManagedRouteInvalidCode => "REPLAY_MANAGED_ROUTE_UNAVAILABLE",
                    ReplayOperation.ManagedRouteBusyCode => "REPLAY_MANAGED_ROUTE_BUSY",
                    ReplayOperation.ManagedRouteScopeCode => "REPLAY_MANAGED_ROUTE_SCOPE",
                    ReplayOperation.ManagedRouteUnsupportedCode => "REPLAY_MANAGED_ROUTE_UNSUPPORTED",
                    ReplayOperation.ManagedRoutePolicyCode => "REPLAY_MANAGED_ROUTE_POLICY",
                    ReplayOperation.ManagedRouteLoopCode => "REPLAY_MANAGED_ROUTE_LOOP",
                    ReplayOperation.ManagedRouteRefusedCode => ManagedReplayUi.RefusalKey(
                        item.ManagedRefusal,
                        "REPLAY_MANAGED_REFUSED_",
                        "REPLAY_MANAGED_REFUSED_UNKNOWN"),
                    _ => "REPLAY_MANAGED_ROUTE_FAILED",
                });

        // The outcome of Reissue and verify: the counts, including the requests not verified, then each request whose replay
        // differed and how (at most 20).
        internal static string VerifySummary(ReplayResult result)
        {
            int notVerified = NotVerified(result);
            var summary = new StringBuilder(notVerified == 0
                ? Localization.GetLocalizedString(
                    "REPLAY_VERIFY_SUMMARY", result.Items.Count, result.Matched, result.Mismatched, result.Failed)
                : Localization.GetLocalizedString(
                    "REPLAY_VERIFY_SUMMARY_NOT_VERIFIED",
                    result.Items.Count,
                    result.Matched,
                    result.Mismatched,
                    result.Failed,
                    notVerified));
            foreach (ReplayItemResult item in result.Items.Where(item => item.Verification is { Matches: false }).Take(20))
            {
                summary.Append('\n').Append(Localization.GetLocalizedString(
                    "REPLAY_VERIFY_DIFFERENCE", item.RequestNumber, VerifyDiffWording.Differences(item.Verification)));
            }

            return summary.ToString();
        }

        // The sends of a Reissue and verify run that got a response but were not compared with the captured one, because
        // no response was captured for them, or it was recorded without its body (ReplayOperation.VerifySkippedCode). They
        // count as neither matched nor differed.
        internal static int NotVerified(ReplayResult result) =>
            result.Items.Count(item => item.Outcome == ReplayOutcome.Completed && item.Verification == null);

        private void CancelReissue_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute =
                _reissuePreparation?.Cancellation is { IsCancellationRequested: false } ||
                _reissueCancellation is { IsCancellationRequested: false };
            e.Handled = true;
        }

        private void CancelReissue_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            CancelReissue();
            e.Handled = true;
        }

        internal void CancelReissue()
        {
            MarkReissueCancelledByUser();
            if (_reissuePreparation?.Cancellation is { IsCancellationRequested: false } preparation)
            {
                preparation.Cancel();
            }
            else if (_reissueCancellation is { IsCancellationRequested: false } cancellation)
            {
                cancellation.Cancel();
            }
        }

        private static void MarkReissueCancelledByUser() => _reissueCancelledByUser = true;

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            AttachContext();
        }

        // An unloaded view keeps the grid's view of the rows, so the selection survives until it is shown again. Only the
        // source view of the one application-wide preparation cancels that preparation when it unloads. No composition in
        // its list outlives it, nor Shift+R's menu (ReplayKeyboard).
        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_reissuePreparation is { Cancellation.IsCancellationRequested: false } preparation &&
                ReferenceEquals(preparation.Source, this))
            {
                preparation.Cancellation.Cancel();
            }
            _replayKeyCompositions.Clear();
            ReissueCountsMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
            DetachContext(releaseView: false);
        }

        private void UserControl_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsLoaded)
            {
                AttachContext();
            }
            else
            {
                DetachContext(releaseView: true);
            }
            CommandManager.InvalidateRequerySuggested();
        }

        private void AttachContext()
        {
            if (!TryGetCaptureContext(DataContext, out var context, out var controller))
            {
                DetachContext(releaseView: true);
                return;
            }
            CheckButton.Content = Localization.GetLocalizedString(
                context.DeviceType == DeviceType.GenericProxyDevice ? "PROXY_SETUP_DETAILS" : "WEBCAP_CHECK");
            if (ReferenceEquals(controller, _attachedController) &&
                ReferenceEquals(controller.ProxyConnections, _attachedConnections))
            {
                return;
            }
            DetachContext(releaseView: false);
            _attachedController = controller;
            controller.PropertyChanged += CaptureConnectionView_ControllerChanged;
            SetValue(BreakpointsPropertyKey, BreakpointsPresenter.For(controller));
            UpdateFilterSources();
            AttachConnections(controller.ProxyConnections);
            ShowConnections(controller.ProxyConnections, startOnSelection: true);
            _attachedGridItems = ConnectionList.Items;
            _attachedGridItems.CollectionChanged += CaptureConnectionView_CollectionChanged;
            UpdateProcessSpec(reselect: true);
            RequestFilterRefresh();
        }

        // Stops following the capture. releaseView also gives up the grid's view of the rows, when the view no longer
        // shows any capture.
        private void DetachContext(bool releaseView)
        {
            _pendingFilterRefresh?.Abort();
            _pendingFilterRefresh = null;
            _pendingProcessIndicator?.Abort();
            _pendingProcessIndicator = null;
            _processEditTimer?.Stop();
            if (_attachedGridItems != null)
            {
                _attachedGridItems.CollectionChanged -= CaptureConnectionView_CollectionChanged;
                _attachedGridItems = null;
            }
            if (_attachedController != null)
            {
                _attachedController.PropertyChanged -= CaptureConnectionView_ControllerChanged;
                _attachedController = null;
            }
            ClearValue(BreakpointsPropertyKey);
            DetachConnections();
            if (ConnectionList != null)
            {
                if (ReferenceEquals(ConnectionList.Items.Filter, _connectionFilter))
                {
                    ConnectionList.Items.Filter = null;
                }
                SetLiveFiltering(false, false);
                if (releaseView)
                {
                    ReleaseConnectionsView();
                }
            }
            UpdateFilterSources();
            if (ProcessFilterIndicator != null)
            {
                UpdateProcessSpec(reselect: true);
            }
        }

        private void AttachConnections(ProxyConnectionsCollection connections)
        {
            DetachConnections();
            _attachedConnections = connections;
            if (connections != null)
            {
                connections.CollectionChanged += CaptureConnections_CollectionChanged;
                foreach (var model in connections)
                {
                    ObserveConnection(model);
                }
            }
        }

        // The grid shows its own view of the rows for as long as it shows that collection, and follows that view's
        // current row. Like the bindings it replaces, a view shown on attach starts on the capture's selected row, or on
        // none, and the view of a replacing collection starts on its first row.
        private void ShowConnections(ProxyConnectionsCollection connections, bool startOnSelection)
        {
            if (_connectionsView != null && ReferenceEquals(_connectionsView.SourceCollection, connections))
            {
                return;
            }
            if (connections == null)
            {
                ReleaseConnectionsView();
                return;
            }
            var view = new ListCollectionView(connections);
            if (startOnSelection)
            {
                view.MoveCurrentTo(_attachedController?.SelectedConnectionModel);
            }
            SetLiveFiltering(false, false);
            ListCollectionView previous = _connectionsView;
            _connectionsView = view;
            ConnectionList.ItemsSource = view;
            RetireConnectionsView(previous);
        }

        private void ReleaseConnectionsView()
        {
            ListCollectionView retired = _connectionsView;
            if (retired == null)
            {
                return;
            }
            SetLiveFiltering(false, false);
            _connectionsView = null;
            if (ReferenceEquals(ConnectionList.ItemsSource, retired))
            {
                ConnectionList.ItemsSource = null;
            }
            RetireConnectionsView(retired);
        }

        // The grid no longer shows the retired view, but that view may be handling the rows' notification that retired
        // it, and detaching it from the rows during that notification breaks it. It stops observing the rows once the
        // notification has finished; the operation holds that view, never the one that replaced it.
        private void RetireConnectionsView(ListCollectionView retired)
        {
            if (retired != null)
            {
                _ = Dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(retired.DetachFromSourceCollection));
            }
        }

        private void DetachConnections()
        {
            if (_attachedConnections != null)
            {
                _attachedConnections.CollectionChanged -= CaptureConnections_CollectionChanged;
                _attachedConnections = null;
            }
            DetachObservedItems();
        }

        private void DetachObservedItems()
        {
            foreach (var model in _observedConnections)
            {
                model.PropertyChanged -= ProxyConnectionModel_PropertyChanged;
            }
            _observedConnections.Clear();
            _processRows.Clear();
            _processIncluded = 0;
            _processUnknown = 0;
            RequestProcessIndicatorUpdate();
        }

        private void ObserveConnection(ProxyConnectionModel model)
        {
            if (_observedConnections.Add(model))
            {
                model.PropertyChanged += ProxyConnectionModel_PropertyChanged;
                UpdateFilters(model);
                if (_observedConnections.Contains(model))
                {
                    TrackProcess(model);
                }
            }
        }

        private void CaptureConnections_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (!ReferenceEquals(sender, _attachedConnections))
            {
                return;
            }
            RequestSearchCount();
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                DetachObservedItems();
                foreach (var model in _attachedConnections)
                {
                    ObserveConnection(model);
                }
                if (_processMatcher != null && _observedConnections.Count != 0)
                {
                    SelectProcesses();
                }
                return;
            }
            if (e.OldItems != null)
            {
                foreach (ProxyConnectionModel model in e.OldItems)
                {
                    if (_observedConnections.Remove(model))
                    {
                        model.PropertyChanged -= ProxyConnectionModel_PropertyChanged;
                        UntrackProcess(model);
                    }
                }
            }
            if (e.NewItems != null)
            {
                foreach (ProxyConnectionModel model in e.NewItems)
                {
                    ObserveConnection(model);
                }
            }
        }

        private bool IncludeConnection(object item)
        {
            if (item is not ProxyConnectionModel model)
            {
                return false;
            }
            return (!StatusFilters.IsFilterEnabled ||
                _statusValues.IsChecked(model.Status)) &&
                (!HostFilters.IsFilterEnabled ||
                _hostValues.IsChecked(model.Host)) &&
                (!MethodFilters.IsFilterEnabled ||
                _methodValues.IsChecked(model.Method)) &&
                (_processMatcher == null ||
                IsShownByProcessFilter(model)) &&
                (!_search.IsActive || _search.Matches(model));
        }

        private void CaptureConnectionView_ControllerChanged(object sender, PropertyChangedEventArgs args)
        {
            if (!ReferenceEquals(sender, _attachedController))
            {
                return;
            }
            if (string.IsNullOrEmpty(args.PropertyName) ||
                args.PropertyName is nameof(WebServiceDeviceCaptureController.ProxyConnections) or
                    nameof(WebServiceDeviceCaptureController.StatusFilterList) or
                    nameof(WebServiceDeviceCaptureController.HostFilterList) or
                    nameof(WebServiceDeviceCaptureController.MethodFilterList))
            {
                UpdateFilterSources();
                bool replaced = !ReferenceEquals(_attachedConnections, _attachedController.ProxyConnections);
                if (replaced)
                {
                    AttachConnections(_attachedController.ProxyConnections);
                    ShowConnections(_attachedController.ProxyConnections, startOnSelection: false);
                }
                UpdateProcessSpec(reselect: replaced);
                RequestFilterRefresh();
            }
            else if (args.PropertyName == nameof(WebServiceDeviceCaptureController.ProcessFilter) &&
                UpdateProcessSpec(reselect: false))
            {
                // A notification without new selectors changes nothing.
                RequestFilterRefresh();
            }
            if (!_deleting &&
                (string.IsNullOrEmpty(args.PropertyName) ||
                    args.PropertyName == nameof(WebServiceDeviceCaptureController.SelectedConnectionModel)))
            {
                WebServiceDeviceCaptureController controller =
                    (sender as WebServiceDeviceCaptureController);

                if (controller.SelectedConnectionModel != null)
                {
                    ConnectionList.ScrollIntoView(controller.SelectedConnectionModel);
                }
            }
        }

        private void CaptureConnectionView_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (!_deleting && AutoScroll && ConnectionList.Items.Count > 0 && !_notAtBottom)
                ConnectionList.ScrollIntoView(ConnectionList.Items[^1]);
        }

        private void ProxyConnectionModel_PropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            if (sender is not ProxyConnectionModel model || !_observedConnections.Contains(model))
            {
                return;
            }
            if (string.IsNullOrEmpty(args.PropertyName) ||
                args.PropertyName is nameof(ProxyConnectionModel.Status) or
                    nameof(ProxyConnectionModel.Host) or nameof(ProxyConnectionModel.Method))
            {
                UpdateFilters(model);
            }
            // A late process resolution only updates the counts; live filtering moves that one row in or out of the grid.
            if ((string.IsNullOrEmpty(args.PropertyName) ||
                args.PropertyName is nameof(ProxyConnectionModel.ClientProcess) or
                    nameof(ProxyConnectionModel.IsProcessResolving)) &&
                _observedConnections.Contains(model))
            {
                TrackProcess(model);
            }
        }

        private void OnFiltersChanged(object sender, RoutedEventArgs e)
        {
            UpdateActiveFilterCount();
            RequestFilterRefresh();
        }

        // The Filters button that stands in for a folded filter row shows how many filters are on.
        private void UpdateActiveFilterCount()
        {
            if (FiltersHost != null)
            {
                FiltersHost.ActiveFilterCount =
                    new[] { StatusFilters, HostFilters, MethodFilters }.Count(filter => filter is { IsFilterEnabled: true }) +
                    (_attachedController != null && !ProcessFilter.IsEmpty(_processSpec) ? 1 : 0);
            }
            UpdateClearFilters();
        }

        private void RequestFilterRefresh()
        {
            if (_attachedController != null &&
                _pendingFilterRefresh?.Status != DispatcherOperationStatus.Pending)
            {
                _pendingFilterRefresh = Dispatcher.BeginInvoke(
                    DispatcherPriority.Background, new Action(ApplyConnectionFilter));
            }
        }

        private void ApplyConnectionFilter()
        {
            _pendingFilterRefresh = null;
            if (_attachedController == null || ConnectionList.ItemsSource == null)
            {
                return;
            }
            bool processFilterActive = _processMatcher != null;
            var filter = StatusFilters.IsFilterEnabled || HostFilters.IsFilterEnabled || MethodFilters.IsFilterEnabled ||
                processFilterActive || _search.IsActive
                ? _connectionFilter
                : null;
            // One refresh for the whole change, when the deferral ends: assigning the filter, even the one already set,
            // refreshes the view, and WPF refuses an explicit Refresh while the refresh is deferred. While a process
            // filter or a search is set, live filtering re-evaluates a row whose process resolves later, or whose
            // status arrives, so that row is added or removed without refreshing the others.
            using (ConnectionList.Items.DeferRefresh())
            {
                SetLiveFiltering(processFilterActive, _search.IsActive);
                if (filter != null || ConnectionList.Items.Filter != null)
                {
                    ConnectionList.Items.Filter = filter;
                }
            }
            RequestSearchCount();
        }

        private void UpdateFilterSources()
        {
            _statusValues.SetSource(_attachedController?.StatusFilterList);
            _hostValues.SetSource(_attachedController?.HostFilterList);
            _methodValues.SetSource(_attachedController?.MethodFilterList);
        }

        private void UpdateFilters(ProxyConnectionModel item)
        {
            UpdateFilterSources();
            var controller = _attachedController;
            _statusValues.EnsureValue(item.Status, StatusFilters.NewValuesChecked);
            if (!ReferenceEquals(controller, _attachedController) || !_observedConnections.Contains(item))
            {
                return;
            }
            _hostValues.EnsureValue(item.Host, HostFilters.NewValuesChecked);
            if (!ReferenceEquals(controller, _attachedController) || !_observedConnections.Contains(item))
            {
                return;
            }
            _methodValues.EnsureValue(item.Method, MethodFilters.NewValuesChecked);
        }

        private void NetworkShaping_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = TryGetCaptureContext(DataContext, out var context, out var controller) &&
                !context.IsReadOnly && !controller.IsTransitioning && CaptureAppModel.AppModel.CanModifyCaptureData;
        }

        private async void NetworkShaping_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!TryGetCaptureContext(DataContext, out var context, out var controller) || context.IsReadOnly)
            {
                return;
            }
            var dialog = new NetworkShapingWindow(controller.Shaping.Current, controller.BodyTimeoutSeconds, controller.IsRunning)
            {
                Owner = Window.GetWindow(this),
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }
            var result = await controller.ConfigureShapingAsync(dialog.SelectedProfile, dialog.BodyTimeoutSeconds);
            if (!result.Succeeded || result.Diagnostics.Count != 0)
            {
                MessageWindow.Show(
                    result.Succeeded
                        ? string.Join(Environment.NewLine, result.Diagnostics.Select(diagnostic =>
                            Localization.GetLocalizedString(diagnostic.Code == "capture.shaping.notification-failed"
                                ? "SHAPING_NOTIFICATION_WARNING" : "SHAPING_TIMEOUT_WARNING")))
                        : Localization.GetLocalizedString(result.Diagnostics.Any(diagnostic =>
                            diagnostic.Code == SetNetworkShapingOperation.HistoryFullCode)
                                ? "SHAPING_HISTORY_FULL" : "SHAPING_INVALID"),
                    Localization.GetLocalizedString("SHAPING_TITLE"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private void UpstreamGateway_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute =
                TryGetCaptureContext(DataContext, out var context, out var controller) && !context.IsReadOnly &&
                !controller.IsRunning &&
                !controller.IsTransitioning &&
                CaptureAppModel.AppModel.CanModifyCaptureData;
        }

        private async void UpstreamGateway_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!TryGetCaptureContext(DataContext, out var context, out var controller) || context.IsReadOnly ||
                controller.IsRunning ||
                controller.IsTransitioning)
            {
                return;
            }
            try
            {
                CaptureDescriptor capture = CaptureAppModel.AppModel.CaptureCatalog.DescribeTarget(context);
                ICaptureGatewayOperations operations = CaptureAppModel.AppModel.CaptureGatewayOperations;
                CaptureGatewayState state = await operations.GetAsync(capture.Id);
                IReadOnlyList<GatewayCredentialMetadata> credentials = await operations.ListCredentialsAsync();
                var dialog = new UpstreamGatewayWindow(
                    state.Settings ?? new CaptureGatewaySettings(CaptureGatewayKind.Direct),
                    credentials,
                    operations)
                {
                    Owner = Window.GetWindow(this),
                };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }
                CaptureGatewaySetResult result = await operations.SetAsync(
                    capture.Id,
                    state.Revision,
                    dialog.SelectedSettings);
                if (!result.Succeeded)
                {
                    MessageWindow.Show(
                        GatewayFailureMessage(result.Failure),
                        Localization.GetLocalizedString("GATEWAY_MESSAGE_CAPTION"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            catch (CaptureGatewayException exception)
            {
                MessageWindow.Show(
                    GatewayFailureMessage(exception.Failure),
                    Localization.GetLocalizedString("GATEWAY_MESSAGE_CAPTION"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                MessageWindow.Show(
                    GatewayUnexpectedFailureMessage(),
                    Localization.GetLocalizedString("GATEWAY_MESSAGE_CAPTION"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        internal static string GatewayFailureMessage(CaptureGatewayFailure failure) =>
            Localization.GetLocalizedString(failure switch
            {
                CaptureGatewayFailure.TargetNotFound => "GATEWAY_FAILURE_TARGET_NOT_FOUND",
                CaptureGatewayFailure.UnsupportedCapture => "GATEWAY_FAILURE_UNSUPPORTED",
                CaptureGatewayFailure.ReadOnlyCapture => "GATEWAY_FAILURE_READ_ONLY",
                CaptureGatewayFailure.CaptureRunning => "GATEWAY_FAILURE_RUNNING",
                CaptureGatewayFailure.CaptureBusy => "GATEWAY_FAILURE_BUSY",
                CaptureGatewayFailure.SourceChanged => "GATEWAY_FAILURE_SOURCE_CHANGED",
                CaptureGatewayFailure.InvalidConfiguration => "GATEWAY_FAILURE_INVALID",
                CaptureGatewayFailure.InvalidCredential => "GATEWAY_FAILURE_CREDENTIAL_INVALID",
                CaptureGatewayFailure.CredentialUnavailable => "GATEWAY_FAILURE_CREDENTIAL_UNAVAILABLE",
                CaptureGatewayFailure.CredentialInUse => "GATEWAY_FAILURE_CREDENTIAL_IN_USE",
                CaptureGatewayFailure.CredentialCapacityExceeded =>
                    "GATEWAY_FAILURE_CREDENTIAL_FULL",
                CaptureGatewayFailure.CredentialStoreUnavailable => "GATEWAY_FAILURE_CREDENTIAL_STORE",
                CaptureGatewayFailure.PersistenceFailed => "GATEWAY_FAILURE_PERSISTENCE",
                _ => "GATEWAY_FAILURE_UNEXPECTED",
            });

        internal static string GatewayUnexpectedFailureMessage() =>
            Localization.GetLocalizedString("GATEWAY_FAILURE_UNEXPECTED");

        private async void ChangePort_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (TryGetCaptureContext(DataContext, out var context, out var controller))
            {
                await ShowPortChangeAsync(context, controller);
            }
        }

        internal static bool CanChangeProxyPort(object dataContext) =>
            TryGetCaptureContext(dataContext, out var context, out var controller) &&
            !context.IsReadOnly && controller.CanBeginTransition &&
            (CaptureAppModel.AppModel.CanModifyCaptureData ||
                CaptureAppModel.AppModel.CanCancelOwnedManagedReplay(context));

        internal static async Task ShowPortChangeAsync(
            ICaptureDeviceContext context, WebServiceDeviceCaptureController controller, ICaptureDevices devices = null)
        {
            if (context.IsReadOnly || !controller.CanBeginTransition ||
                (!CaptureAppModel.AppModel.CanModifyCaptureData &&
                    !CaptureAppModel.AppModel.CanCancelOwnedManagedReplay(context)))
            {
                return;
            }
            try
            {
                var dialog = new ProxyPortChangeWindow(controller.Port, controller.PendingPort, context.DeviceType)
                {
                    Owner = Application.Current.MainWindow
                };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }
                if (!CaptureAppModel.AppModel.CanModifyCaptureData &&
                    !CaptureAppModel.AppModel.CanCancelOwnedManagedReplay(context))
                {
                    throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_OPERATION_BUSY"));
                }
                var capture = CaptureAppModel.AppModel.CaptureCatalog.DescribeTarget(context);
                await (devices ?? CaptureAppModel.AppModel.CaptureDevices).SetPendingProxyPortAsync(
                    capture.Id, capture.Revision, dialog.SelectedPort);
                if (!dialog.ApplyNow || !controller.HasPendingPort)
                {
                    return;
                }

                if (RefusesStartWithUnappliedBreakpoints(controller, Application.Current.MainWindow))
                {
                    return;
                }
                if (context.DeviceType == DeviceType.XboxConsole && !GDKXHelper.IsGDKXInstalled(true))
                {
                    return;
                }
                var manual = context.DeviceType == DeviceType.GenericProxyDevice;
                if (manual && MessageWindow.Show(
                    Localization.GetLocalizedString("PROXY_PORT_MANUAL_CONFIRM", controller.Port, controller.PendingPort),
                    Localization.GetLocalizedString("PROXY_PORT_CHANGE"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    labels: new MessageLabels(Localization.GetLocalizedString("PROXY_PORT_MANUAL_ACTION"))) != MessageBoxResult.Yes)
                {
                    return;
                }
                // Local-test captures advertise 127.0.0.1 as their proxy address.
                var host = context.DeviceType switch
                {
                    DeviceType.LocalPC => "127.0.0.1",
                    DeviceType.GenericProxyDevice => await CaptureAppModel.AppModel.CaptureProxyOperations
                        .GetSourceAddressesAsync(capture.Id) is [var first, ..] ? first
                        : throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_NO_LOCAL_ADDRESS")),
                    _ => await SelectProxyHostAsync(context)
                };
                if (host == null)
                {
                    return;
                }
                await ExecuteProxyActionAsync(context, CaptureProxyAction.ApplyPendingPort, host);
                if (manual)
                {
                    controller.ShowGenericProxyDetails();
                }
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
            {
                // The controller retains the phase-specific recovery status.
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                ShowProxyOperationError(ex);
            }
            finally
            {
                controller.RaisePropertyChange(nameof(controller.IsRunning));
            }
        }

        private async void DiscardPort_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (TryGetCaptureContext(DataContext, out var context, out var controller) &&
                !context.IsReadOnly && CaptureAppModel.AppModel.CanModifyCaptureData)
            {
                try
                {
                    var capture = CaptureAppModel.AppModel.CaptureCatalog.DescribeTarget(context);
                    await CaptureAppModel.AppModel.CaptureDevices.SetPendingProxyPortAsync(
                        capture.Id, capture.Revision, null);
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    ShowProxyOperationError(ex);
                }
            }
        }

        private void CancelPort_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (TryGetCaptureContext(DataContext, out _, out var controller))
            {
                controller.CancelPortChange();
            }
        }

        private static async Task<string> SelectProxyHostAsync(ICaptureDeviceContext context)
        {
            var captureId = CaptureAppModel.AppModel.CaptureCatalog.DescribeTarget(context).Id;
            var sourceAddresses = (await CaptureAppModel.AppModel.CaptureProxyOperations
                .GetSourceAddressesAsync(captureId)).Select(IPAddress.Parse).ToArray();
            if (sourceAddresses.Length == 0)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_NO_LOCAL_ADDRESS"));
            }
            if (sourceAddresses.Length == 1)
            {
                return sourceAddresses[0].ToString();
            }
            var destinationAddress = await PublicUtilities.ResolveIP4AddressAsync(context.DeviceName);
            if (destinationAddress == null)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("DNS_RESOLVE_ERROR_MESSAGE", context.DeviceName));
            }
            var models = sourceAddresses.Select((address, index) =>
                new PingableSourceAddressModel(address, destinationAddress, index == 0)).ToList();
            var selector = new SourceAddressWindow
            {
                Owner = Application.Current.MainWindow,
                DataContext = models
            };
            return selector.ShowDialog() == true ? selector.SelectedSourceAddress.SourceAddress.ToString() : null;
        }

        private async void EnableDevice_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!TryGetCaptureContext(DataContext, out var captureDeviceContext, out var wsdcc) ||
                !wsdcc.CanBeginTransition)
            {
                return;
            }

            if (wsdcc.HasPendingPort)
            {
                await ShowPortChangeAsync(captureDeviceContext, wsdcc);
                return;
            }

            try
            {
                var host = captureDeviceContext.DeviceType == DeviceType.LocalPC ? "127.0.0.1" :
                    await SelectProxyHostAsync(captureDeviceContext);
                if (host != null)
                {
                    await ExecuteProxyActionAsync(captureDeviceContext, CaptureProxyAction.Enable, host);
                    if (captureDeviceContext.DeviceType == DeviceType.GenericProxyDevice)
                        wsdcc.ShowGenericProxyDetails();
                }
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                ShowProxyOperationError(ex);
            }
        }

        private async void DisableDevice_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!TryGetCaptureContext(DataContext, out var context, out var wsdcc) ||
                wsdcc.IsTransitioning ||
                !CaptureAppModel.AppModel.CanStopCapture(context))
            {
                return;
            }

            try
            {
                await ExecuteProxyActionAsync(context, CaptureProxyAction.Disable, null);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                ShowProxyOperationError(ex);
            }
        }

        private static async Task ExecuteProxyActionAsync(
            ICaptureDeviceContext context, CaptureProxyAction action, string sourceAddress)
        {
            var model = CaptureAppModel.AppModel;
            var capture = model.CaptureCatalog.DescribeTarget(context);
            CaptureProxyPreflight plan;
            try
            {
                plan = await model.CaptureProxyOperations.PrepareAsync(capture.Id, capture.Revision, action, sourceAddress);
            }
            catch (CaptureProxyException exception) when (exception.Failure == CaptureProxyFailure.GdkRequired)
            {
                GDKXHelper.IsGDKXInstalled(true);
                return;
            }
            if (plan.MayRestartConsole && MessageWindow.Show(
                Localization.GetLocalizedString("PROXY_CONFIGURATION_APPROVAL", plan.TargetAddress,
                    action, plan.Configuration, plan.Endpoint?.ToString() ?? "-", plan.SourceAddress ?? "-"),
                Localization.GetLocalizedString("PROXY_ERROR_RESTART_REQUIRED"), MessageBoxButton.OKCancel,
                MessageBoxImage.Exclamation) != MessageBoxResult.OK)
                return;
            var result = await model.CaptureProxyOperations.ExecuteAsync(plan);
            if (!result.Succeeded)
                throw new CaptureProxyException(result.Failure);
        }

        private async void CheckDevice_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!CanCheckDevice(DataContext) ||
                !TryGetCaptureContext(DataContext, out var captureDeviceContext, out var wsdcc))
            {
                return;
            }

            try
            {
                if (captureDeviceContext.DeviceType == DeviceType.GenericProxyDevice)
                {
                    wsdcc.ShowGenericProxyDetails();
                    return;
                }
                if (captureDeviceContext.DeviceType == DeviceType.XboxConsole && !GDKXHelper.IsGDKXInstalled(true))
                {
                    return;
                }
                var capture = CaptureAppModel.AppModel.CaptureCatalog.DescribeTarget(captureDeviceContext);
                var configuration = await CaptureAppModel.AppModel.CaptureDevices.GetDeviceAsync(capture.Id, true);
                var endpoint = configuration.Endpoint == null ? "-" :
                    new ProxyEndpoint(configuration.Endpoint.Host, configuration.Endpoint.Port).ToString();
                var message = configuration.ProxyState switch
                {
                    CaptureDeviceProxyState.Enabled => Localization.GetLocalizedString(
                        "PROXY_CHECK_ENDPOINT", endpoint, wsdcc.Port) +
                        (wsdcc.HasPendingPort ? "\n" + Localization.GetLocalizedString("PROXY_PORT_PENDING", wsdcc.PendingPort) : string.Empty),
                    CaptureDeviceProxyState.Disabled => Localization.GetLocalizedString("PROXY_CHECK_STATUS_MESSAGE_DISABLED"),
                    CaptureDeviceProxyState.Unreachable => Localization.GetLocalizedString("PROXY_CHECK_STATUS_MESSAGE_CONSOLE_UNREACHABLE"),
                    _ => Localization.GetLocalizedString("PROXY_CHECK_STATUS_MESSAGE_UNKNOWN", configuration.ProxyState)
                };
                MessageWindow.Show(message, Localization.GetLocalizedString("PROXY_CHECK_STATUS_TITLE"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                ShowProxyOperationError(ex);
            }
        }

        private async void StartStopCapture_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!TryGetCaptureContext(DataContext, out var captureDeviceContext, out var wsdcc))
            {
                return;
            }

            var start = e.Parameter as bool?;

            try
            {
                if (start.GetValueOrDefault())
                {
                    if (RefusesStartWithUnappliedBreakpoints(wsdcc, Window.GetWindow(this)))
                    {
                        return;
                    }

                    if (wsdcc.HasPendingPort)
                    {
                        await ShowPortChangeAsync(captureDeviceContext, wsdcc);
                        return;
                    }
                    if (captureDeviceContext.DeviceType == DeviceType.XboxConsole &&
                        !GDKXHelper.IsGDKXInstalled(true))
                    {
                        return;
                    }

                    bool armRequested = wsdcc.Breakpoints.Configuration.PauseEnabled;
                    var result = armRequested
                        ? await CaptureAppModel.AppModel.CaptureOperations.SetRunningAsync(
                            captureDeviceContext, CaptureStartIntent.ArmBreakpoints)
                        : await CaptureAppModel.AppModel.CaptureOperations.SetRunningAsync(
                            captureDeviceContext, true);
                    if (result.Failure == CaptureOperationFailure.BreakpointsUnavailable)
                    {
                        string message = wsdcc.GatewayRequiresAuthorizedBreakpointPlan(wsdcc.Breakpoints.Configuration)
                            ? "BREAKPOINTS_STATUS_GATEWAY_SCOPE_REQUIRED"
                            : "BREAKPOINTS_START_UNAVAILABLE";
                        ShowBreakpointsStartRefusal(Window.GetWindow(this), message, MessageBoxImage.Warning);
                    }
                    else if (result.Failure is CaptureOperationFailure.GatewayConfigurationInvalid or
                        CaptureOperationFailure.GatewayCredentialUnavailable)
                    {
                        ShowGatewayStartRefusal(result.Failure);
                    }
                    else if (result.Changed &&
                        captureDeviceContext.DeviceType == DeviceType.GenericProxyDevice)
                    {
                        wsdcc.ShowGenericProxyDetails();
                    }
                }
                else
                {
                    await StopCaptureWithStatusAsync(captureDeviceContext);
                }
            }
            catch (CapturePrerequisiteException ex) when (ex.Failure == CaptureOperationFailure.BreakpointsUnavailable)
            {
                string message = wsdcc.GatewayRequiresAuthorizedBreakpointPlan(wsdcc.Breakpoints.Configuration)
                    ? "BREAKPOINTS_STATUS_GATEWAY_SCOPE_REQUIRED"
                    : "BREAKPOINTS_START_UNAVAILABLE";
                ShowBreakpointsStartRefusal(Window.GetWindow(this), message, MessageBoxImage.Warning);
            }
            catch (CapturePrerequisiteException ex) when (
                ex.Failure is CaptureOperationFailure.GatewayConfigurationInvalid or
                    CaptureOperationFailure.GatewayCredentialUnavailable)
            {
                ShowGatewayStartRefusal(ex.Failure);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                ShowProxyOperationError(ex);
            }
            finally
            {
                wsdcc.RaisePropertyChange(nameof(wsdcc.IsRunning));
            }
        }

        // Refuse start while unapplied breakpoint changes would otherwise be silently ignored.
        internal static bool RefusesStartWithUnappliedBreakpoints(WebServiceDeviceCaptureController controller, Window owner)
        {
            BreakpointsPresenter breakpoints = BreakpointsPresenter.For(controller);
            if (!breakpoints.IsSupported || !breakpoints.IsDirty)
            {
                return false;
            }
            ShowBreakpointsStartRefusal(owner, "BREAKPOINTS_START_UNAPPLIED", MessageBoxImage.Information);
            return true;
        }

        private static void ShowBreakpointsStartRefusal(Window owner, string key, MessageBoxImage icon) =>
            MessageWindow.Show(owner, Localization.GetLocalizedString(key),
                Localization.GetLocalizedString("BREAKPOINTS_START_TITLE"), MessageBoxButton.OK, icon);

        private static void ShowGatewayStartRefusal(CaptureOperationFailure failure) =>
            MessageWindow.Show(
                Localization.GetLocalizedString(
                    failure == CaptureOperationFailure.GatewayCredentialUnavailable
                        ? "GATEWAY_START_CREDENTIAL"
                        : "GATEWAY_START_INVALID"),
                Localization.GetLocalizedString("GATEWAY_MESSAGE_CAPTION"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

        // Selection respects existing filters/search and reports a hidden paused request.
        private string ShowPausedRequest(BreakpointPauseRow row)
        {
            ArgumentNullException.ThrowIfNull(row);
            WebServiceDeviceCaptureController controller = _attachedController;
            if (controller == null || Breakpoints is not { } breakpoints || !breakpoints.Rows.Contains(row))
            {
                return BreakpointsPresenter.Text("BREAKPOINTS_DECISION_NOT_PENDING", row.RequestNumber);
            }
            if (row.Row == default)
            {
                return BreakpointsPresenter.Text("BREAKPOINTS_SHOW_NO_ROW", row.RequestNumber);
            }
            if (controller.ProxyConnections.ByKey(row.Row) is not { } model)
            {
                return BreakpointsPresenter.Text("BREAKPOINTS_SHOW_REMOVED", row.RequestNumber);
            }
            ApplyPendingFilters();
            if (!ConnectionList.Items.Contains(model))
            {
                return BreakpointsPresenter.Text("BREAKPOINTS_SHOW_FILTERED", row.RequestNumber);
            }

            ConnectionList.SelectedItem = model;
            _connectionsView?.MoveCurrentTo(model);
            ReqestResponseTab.IsSelected = true;
            ConnectionList.ScrollIntoView(model);
            ConnectionList.UpdateLayout();
            DataGridColumn column = ConnectionList.Columns
                .Where(candidate => candidate.Visibility == Visibility.Visible)
                .OrderBy(candidate => candidate.DisplayIndex)
                .FirstOrDefault();
            if (column == null)
            {
                ConnectionList.CurrentItem = model;
                ConnectionList.Focus();
                return null;
            }
            ConnectionList.CurrentCell = new DataGridCellInfo(model, column);
            if (column.GetCellContent(model)?.Parent is not DataGridCell cell || !cell.Focus())
            {
                ConnectionList.Focus();
            }
            return null;
        }

        private static async Task StopCaptureWithStatusAsync(
            ICaptureDeviceContext captureDeviceContext)
        {
            var progressModel = new WebProxyStopProgressModel();
            var progress = new Progress<WebProxyStopProgress>(
                progressModel.Update);

            var stopTask = CaptureAppModel.AppModel.CaptureOperations.SetRunningAsync(
                captureDeviceContext, false, progress);

            var shouldShowProgress =
                await WebProxyStopProgressWindow.ShouldShowAsync(
                    stopTask,
                    StopDialogDelay);
            if (shouldShowProgress && !stopTask.IsCompleted)
            {
                var progressWindow = new WebProxyStopProgressWindow(
                    stopTask,
                    progressModel)
                {
                    Owner = Application.Current.MainWindow
                };
                progressWindow.ShowDialog();
            }

            await stopTask;
        }

        private static void ShowProxyOperationError(Exception ex)
        {
            PublicUtilities.AppLog(LogLevel.ERROR, $"Web proxy operation failed: {ex}");
            MessageWindow.Show(
                CaptureUtilities.GetProxyOperationErrorMessage(ex),
                Localization.GetLocalizedString("PROXY_CAPTURE_ERROR_TITLE"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }

        private void ChangePort_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = CanChangeProxyPort(DataContext);
        }

        private void DiscardPort_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            ChangePort_CanExecute(sender, e);
            e.CanExecute = e.CanExecute &&
                TryGetCaptureContext(DataContext, out _, out var controller) && controller.HasPendingPort;
        }

        private void CancelPort_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = TryGetCaptureContext(DataContext, out _, out var controller) &&
                controller.IsPortChangeInProgress;
        }

        private void StartStopCapture_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = false;
            if (TryGetCaptureContext(DataContext, out var captureDeviceContext, out var wsdcc))
            {
                e.CanExecute = !captureDeviceContext.IsReadOnly &&
                    !wsdcc.IsTransitioning &&
                    (wsdcc.IsRunning
                        ? CaptureAppModel.AppModel.CanStopCapture(captureDeviceContext)
                        : CaptureAppModel.AppModel.CanModifyCaptureData);
            }
        }

        internal static bool CanCheckDevice(object dataContext) =>
            TryGetCaptureContext(dataContext, out var context, out _) &&
            !context.IsReadOnly &&
            context.DeviceType is DeviceType.XboxConsole or DeviceType.GenericProxyDevice;

        internal static string EgressDisplayText(EgressProvenance egress) =>
            Localization.GetLocalizedString(egress switch
            {
                EgressProvenance.NotForwarded => "EGRESS_NOT_FORWARDED",
                EgressProvenance.Direct => "EGRESS_DIRECT",
                EgressProvenance.Upstream => "EGRESS_UPSTREAM",
                _ => "EGRESS_UNKNOWN",
            });

        internal static EgressProvenance ParseEgressKind(string kind) =>
            Enum.TryParse(kind, out EgressProvenance egress) ? egress : EgressProvenance.Unknown;

        internal static string EgressDisplayTextFromKind(string kind) => EgressDisplayText(ParseEgressKind(kind));

        private void CheckDevice_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = CanCheckDevice(DataContext);
        }

        private void Enable_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute =
                TryGetCaptureContext(DataContext, out var captureDeviceContext, out var wsdcc) &&
                captureDeviceContext.DeviceType == DeviceType.XboxConsole &&
                !captureDeviceContext.IsReadOnly &&
                wsdcc.CanBeginTransition &&
                CaptureAppModel.AppModel.CanModifyCaptureData;
        }

        private void Disable_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute =
                TryGetCaptureContext(DataContext, out var captureDeviceContext, out var wsdcc) &&
                captureDeviceContext.DeviceType == DeviceType.XboxConsole &&
                !captureDeviceContext.IsReadOnly &&
                !wsdcc.IsTransitioning &&
                CaptureAppModel.AppModel.CanStopCapture(captureDeviceContext);
        }

        // Right-click and the menu key both open the context menu of the row that owns the
        // event source; the target is snapshotted here instead of using the selected row.
        private void ConnectionList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (HostListContextMenu.FindOwner(e.OriginalSource) is not DataGridRow row)
            {
                return;
            }
            if (!TryGetCaptureContext(DataContext, out ICaptureDeviceContext tab, out var controller))
            {
                e.Handled = true;
                return;
            }

            HostListContextMenu.Populate(
                row.ContextMenu,
                controller.HostListPolicy,
                (row.Item as ProxyConnectionModel)?.ActionableHost,
                "HOST_LIST_NO_HOST",
                row);
            IReadOnlyList<ProxyConnectionModel> captures = CapturesFor(row);
            if (LookState.Current.IsNewLook)
            {
                AddRequestGroup(row.ContextMenu, row, captures, tab.IsReadOnly);
            }
            else
            {
                row.ContextMenu.Items.Add(new Separator());
                row.ContextMenu.Items.Add(new MenuItem
                {
                    Header = Localization.GetLocalizedString("COMPOSER_TITLE"),
                    Command = WebServiceProxyCommands.EditAndResend,
                    CommandTarget = this,
                    CommandParameter = row.Item
                });
                row.ContextMenu.Items.Add(CreateReplayMenu(captures));
                if (row.Item is ProxyConnectionModel { IsReplay: true } replay)
                {
                    row.ContextMenu.Items.Add(new MenuItem
                    {
                        Header = Localization.GetLocalizedString("VERIFY_DIFF_VIEW"),
                        Command = WebServiceProxyCommands.ViewVerifyDiff,
                        CommandTarget = this,
                        CommandParameter = replay,
                    });
                }
                row.ContextMenu.Items.Add(CreateAutoResponderRulesItem(captures, tab.IsReadOnly, newLook: false));
            }
            CaptureProcessViewAdapter.AddMenuItems(
                row.ContextMenu,
                row.Item as ProxyConnectionModel,
                controller.ProcessFilter,
                row);
            if (LookState.Current.IsNewLook)
            {
                AddSessionsGroup(row.ContextMenu, row, tab.IsReadOnly);
                return;
            }

            row.ContextMenu.Items.Add(new Separator());
            row.ContextMenu.Items.Add(CommandItem("WEBCAP_EXPORT_SELECTED", WebServiceProxyCommands.ExportSelectedSessions, row));
            row.ContextMenu.Items.Add(CommandItem("WEBCAP_EXPORT_VISIBLE", WebServiceProxyCommands.ExportVisibleSessions, row));
            row.ContextMenu.Items.Add(new Separator());
            string readOnly = tab.IsReadOnly ? Localization.GetLocalizedString("CAPTURE_DELETE_READ_ONLY") : null;
            row.ContextMenu.Items.Add(
                DeleteItem("WEBCAP_DELETE_SELECTED", WebServiceProxyCommands.DeleteSelectedSessions, ModifierKeys.None, row, readOnly));
            row.ContextMenu.Items.Add(
                DeleteItem("WEBCAP_DELETE_UNSELECTED", WebServiceProxyCommands.DeleteUnselectedSessions, ModifierKeys.Shift, row, readOnly));
        }

        private static MenuItem CommandItem(string header, RoutedCommand command, IInputElement target) =>
            new() { Header = Localization.GetLocalizedString(header), CommandTarget = target, Command = command };

        // New-look Request group combines resend, replay, verification, and rule actions.
        private void AddRequestGroup(ContextMenu menu, DataGridRow row, IReadOnlyList<ProxyConnectionModel> captures, bool readOnly)
        {
            GroupedMenu.AddGroup(menu, Localization.GetLocalizedString("MENU_GROUP_REQUEST"), null);
            MenuItem edit = GroupedMenu.Item(Localization.GetLocalizedString("COMPOSER_TITLE"), MenuGlyphs.Edit);
            edit.Command = WebServiceProxyCommands.EditAndResend;
            edit.CommandTarget = this;
            edit.CommandParameter = row.Item;
            menu.Items.Add(edit);

            MenuItem replay = CreateReplayMenu(captures);
            MenuRow.SetGlyph(replay, MenuGlyphs.Replay);
            menu.Items.Add(replay);

            if (row.Item is ProxyConnectionModel { IsReplay: true } replayed)
            {
                MenuItem verify = GroupedMenu.Item(Localization.GetLocalizedString("VERIFY_DIFF_VIEW"), MenuGlyphs.Verify);
                verify.Command = WebServiceProxyCommands.ViewVerifyDiff;
                verify.CommandTarget = this;
                verify.CommandParameter = replayed;
                menu.Items.Add(verify);
            }

            menu.Items.Add(CreateAutoResponderRulesItem(captures, readOnly, newLook: true));
        }

        // Accessible text expands the short new-look rule action; eligibility supplies disabled reasons.
        private MenuItem CreateAutoResponderRulesItem(IReadOnlyList<ProxyConnectionModel> captures, bool readOnly, bool newLook)
        {
            bool one = captures.Count == 1;
            string name = one
                ? Localization.GetLocalizedString("MENU_CREATE_AUTORESPONDER_RULE_NAME")
                : Localization.GetLocalizedString("MENU_CREATE_AUTORESPONDER_RULES_NAME", captures.Count);
            MenuItem item = newLook
                ? GroupedMenu.Item(
                    Localization.GetLocalizedString(one ? "MENU_CREATE_AUTORESPONDER_RULE" : "MENU_CREATE_AUTORESPONDER_RULES"),
                    MenuGlyphs.Respond,
                    name)
                : new MenuItem { Header = name };
            bool tooMany = captures.Count > AutoResponderSessionRulesOperation.MaximumSessions;
            item.Command = WebServiceProxyCommands.CreateAutoResponderRules;
            item.CommandTarget = this;
            item.CommandParameter = tooMany ? null : captures;
            item.ToolTip = readOnly
                ? Localization.GetLocalizedString("AUTORESPONDER_SESSIONS_READ_ONLY")
                : tooMany
                    ? Localization.GetLocalizedString("AUTORESPONDER_SESSIONS_TOO_MANY", AutoResponderSessionRulesOperation.MaximumSessions)
                    : null;
            ToolTipService.SetShowOnDisabled(item, true);
            return item;
        }

        private void CreateAutoResponderRules_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = TryGetCaptureContext(DataContext, out ICaptureDeviceContext tab, out var controller) &&
                ReferenceEquals(controller, _attachedController) && !tab.IsReadOnly && controller.AutoResponder != null &&
                e.Parameter is IReadOnlyList<ProxyConnectionModel> { Count: > 0 and <= AutoResponderSessionRulesOperation.MaximumSessions };
            e.Handled = true;
        }

        private async void CreateAutoResponderRules_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Parameter is not IReadOnlyList<ProxyConnectionModel> sessions ||
                !TryGetCaptureContext(DataContext, out ICaptureDeviceContext tab, out _) || tab.IsReadOnly)
            {
                return;
            }

            AutoResponderTab.IsSelected = true;
            await AutoResponderEditor.AddRulesFromSessionsAsync(sessions);
        }

        // The new look's Sessions group: short labels under the group's header; the accessible names say "sessions".
        private static void AddSessionsGroup(ContextMenu menu, IInputElement target, bool readOnly)
        {
            GroupedMenu.AddGroup(menu, Localization.GetLocalizedString("MENU_GROUP_SESSIONS"), null);
            menu.Items.Add(SessionsItem("MENU_EXPORT_SELECTED", MenuGlyphs.Export, WebServiceProxyCommands.ExportSelectedSessions, target));
            menu.Items.Add(SessionsItem("MENU_EXPORT_VISIBLE", MenuGlyphs.Export, WebServiceProxyCommands.ExportVisibleSessions, target));
            string why = readOnly ? Localization.GetLocalizedString("CAPTURE_DELETE_READ_ONLY") : null;
            menu.Items.Add(WithDeleteKey(
                SessionsItem("MENU_DELETE_SELECTED", MenuGlyphs.Delete, WebServiceProxyCommands.DeleteSelectedSessions, target),
                ModifierKeys.None,
                why));
            menu.Items.Add(WithDeleteKey(
                SessionsItem("MENU_DELETE_UNSELECTED", MenuGlyphs.Delete, WebServiceProxyCommands.DeleteUnselectedSessions, target),
                ModifierKeys.Shift,
                why));
        }

        private static MenuItem SessionsItem(string key, string glyph, RoutedCommand command, IInputElement target)
        {
            MenuItem item = GroupedMenu.Item(
                Localization.GetLocalizedString(key), glyph, Localization.GetLocalizedString(key + "_NAME"));
            item.CommandTarget = target;
            item.Command = command;
            return item;
        }

        private void ExportSessions_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = _attachedController != null && CaptureAppModel.AppModel.CanModifyCaptureData &&
                (e.Command == WebServiceProxyCommands.ExportSelectedSessions
                    ? ConnectionList.SelectedItems.Count
                    : ConnectionList.Items.Count) != 0;
            e.Handled = true;
        }

        private async void ExportSessions_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!TryGetCaptureContext(DataContext, out ICaptureDeviceContext tab, out _) ||
                Window.GetWindow(this) is not ICaptureExportDialogService dialogs)
            {
                return;
            }

            // Selectors typed in the process filter editor and not applied yet are part of what the list will show.
            if (_processEditTimer.IsEnabled)
            {
                ApplyProcessEditor();
            }

            CaptureSelectionSpec selection = ExportSelection(e.Command == WebServiceProxyCommands.ExportSelectedSessions);
            await CaptureExportWorkflow.For(dialogs).RunAsync(CaptureAppModel.AppModel, tab, selection, sanitizedOnly: false);
        }

        // The row and timeline menus keep the rows they last opened on. Once a deletion is confirmed, whether it ran,
        // failed or found the tab unavailable, each is closed and let go; a failure is logged, never thrown over the result.
        private void ReleaseMenus()
        {
            foreach (Action release in new Action[]
            {
                () =>
                {
                    var rowMenu = (ContextMenu)Resources["HostListRowMenu"];
                    rowMenu.IsOpen = false;
                    rowMenu.Items.Clear();
                    rowMenu.ClearValue(ContextMenu.PlacementTargetProperty);
                },
                () => TimelineView.ReleaseMenuTargets(),
            })
            {
                try
                {
                    release();
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"Releasing a menu after deleting sessions failed: {exception}");
                }
            }
        }

        // Selectors typed in the process filter editor, and filter changes not applied yet, are part of what the list shows.
        private void ApplyPendingFilters()
        {
            if (_processEditTimer.IsEnabled)
            {
                ApplyProcessEditor();
            }

            if (_pendingFilterRefresh?.Status == DispatcherOperationStatus.Pending)
            {
                _pendingFilterRefresh.Abort();
                ApplyConnectionFilter();
            }
        }

        internal static bool TryGetCaptureContext(
            object dataContext,
            out ICaptureDeviceContext captureDeviceContext,
            out WebServiceDeviceCaptureController captureController)
        {
            if (dataContext is ICaptureDeviceContext context &&
                context.CaptureController is WebServiceDeviceCaptureController controller)
            {
                captureDeviceContext = context;
                captureController = controller;
                return true;
            }

            captureDeviceContext = null;
            captureController = null;
            return false;
        }

        private void ConnectionList_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // we are at the bottom if the ExtentHeight + ViewPortHeight ~= VerticalOffset
            // if they are not ~=, we are not at the bottom, so above, we won't auto scroll
            _notAtBottom = (e.VerticalOffset + 1) < e.ExtentHeight - e.ViewportHeight;
        }
    }

    internal sealed class EgressDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            CaptureConnectionView.EgressDisplayTextFromKind(value as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
