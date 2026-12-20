// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Replay;
using XMAT.Operations.Storage;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture
{
    internal sealed record BreakpointEditUiDraft(
        BreakpointPatch Patch,
        bool MethodChanged,
        bool OriginChanged);

    internal sealed record BreakpointEditConfirmationRequest(
        bool MethodChanged,
        bool OriginChanged);

    internal sealed record BreakpointEditSerializedDraft(
        string Json,
        bool BodyDisplayed);

    internal static class BreakpointEditUiPolicy
    {
        internal static bool CanEditReason(Version clientProtocol)
        {
            ArgumentNullException.ThrowIfNull(clientProtocol);
            return clientProtocol.Major < 2;
        }
    }

    // View lifetime never revokes an armed run; capture lifetime does.
    public partial class BreakpointsView : UserControl
    {
        private const int MaximumDisplayedBodyBase64Characters = 1024 * 1024;
        public static readonly DependencyProperty PresenterProperty = DependencyProperty.Register(
            nameof(Presenter), typeof(BreakpointsPresenter), typeof(BreakpointsView),
            new PropertyMetadata(null, (view, _) => ((BreakpointsView)view).Attach()));

        private readonly DispatcherTimer _ticks;
        private BreakpointsPresenter _attached;
        private BreakpointPauseRow _selectedBefore;
        private int _selectedIndexBefore = -1;
        private bool _focusWithinBefore;
        private BreakpointPauseRow _editingRow;
        private BreakpointPauseSnapshot _editingSnapshot;
        private BreakpointBodyPatch _replacementBody;
        private CancellationTokenSource _editCancellation;
        private long _editRevision;
        private bool _editBusy;

        private static readonly JsonSerializerOptions s_editJson = new()
        {
            WriteIndented = true,
        };
        private static readonly BreakpointBodyPatch s_replacementPlaceholder =
            new(
                Array.Empty<byte>(),
                BreakpointBodyRepresentation.Identity,
                "application/octet-stream");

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
            EditReleaseButton.Content = Text("BREAKPOINTS_EDIT_RELEASE");
            EditReleaseButton.ToolTip = Text("BREAKPOINTS_EDIT_RELEASE_TIP");
            EditHint.Text = Text("BREAKPOINTS_EDIT_RELEASE_TIP");
            AutomationProperties.SetName(EditPatchBox, Text("BREAKPOINTS_EDIT_PATCH_NAME"));
            EditBodyNotice.Text = Text("BREAKPOINTS_EDIT_BODY_NOT_DISPLAYED");
            ReplaceBodyButton.Content = Text("BREAKPOINTS_EDIT_REPLACE_BODY");
            ReplaceBodyButton.ToolTip = Text("BREAKPOINTS_EDIT_REPLACE_BODY");
            ReplaceBodyButton.Click += ReplaceBody_Click;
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
        [TestSeam]
        internal Func<BreakpointPauseRow, BreakpointEditUiDraft> EditDraft { get; set; }
        [TestSeam]
        internal Func<BreakpointEditConfirmationRequest, bool> ConfirmEdit { get; set; }
        [TestSeam]
        internal Func<string> EditBodyFilePath { get; set; }
        [TestSeam]
        internal Func<
            string,
            int,
            CancellationToken,
            Task<byte[]>> EditBodyReader { get; set; }
        [TestSeam]
        internal Func<
            BreakpointPauseSnapshot,
            bool,
            CancellationToken,
            Task<BreakpointEditSerializedDraft>> EditSerializer { get; set; }
        [TestSeam]
        internal Func<
            BreakpointPauseSnapshotRequest,
            CancellationToken,
            Task<OperationResult<BreakpointPauseSnapshot>>>
            EditSnapshotLoader { get; set; }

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
            EditReleaseButton.IsEnabled =
                decidable &&
                row.Operator.EditTarget != null &&
                !_editBusy;
            ReplaceBodyButton.IsEnabled =
                _editingSnapshot != null &&
                CanReplaceBody(_editingSnapshot) &&
                !_editBusy;
            ShowRequestButton.IsEnabled = row != null && ShowRequest != null;
            if (!decidable ||
                _editingRow != null &&
                !ReferenceEquals(row, _editingRow))
            {
                EndInlineEdit();
            }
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

        private async void EditRelease_Click(object sender, RoutedEventArgs e)
        {
            if (PauseGrid.SelectedItem is not BreakpointPauseRow row)
            {
                return;
            }
            long revision = _editRevision;
            CancellationToken cancellationToken =
                _editCancellation?.Token ??
                CancellationToken.None;
            BreakpointEditUiDraft draft;
            if (EditDraft != null)
            {
                draft = EditDraft(row);
            }
            else if (!ReferenceEquals(_editingRow, row))
            {
                await BeginInlineEditAsync(row);
                return;
            }
            else
            {
                try
                {
                    draft = ReadInlineEdit();
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Reading a breakpoint edit patch failed: {exception}");
                    Notice(Text("BREAKPOINTS_EDIT_PATCH_INVALID"));
                    return;
                }
            }
            if (draft == null)
            {
                return;
            }
            BreakpointEditConsent consent = BreakpointEditConsent.None;
            if (draft.MethodChanged || draft.OriginChanged)
            {
                var request = new BreakpointEditConfirmationRequest(
                    draft.MethodChanged,
                    draft.OriginChanged);
                bool confirmed = ConfirmEdit?.Invoke(request) ??
                    MessageWindow.Show(
                        Window.GetWindow(this),
                        Text("BREAKPOINTS_EDIT_CONFIRM_MESSAGE"),
                        Text("BREAKPOINTS_EDIT_CONFIRM_TITLE"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        MessageBoxResult.No,
                        new MessageLabels(
                            Text("BREAKPOINTS_EDIT_CONFIRM_ACTION"),
                            Text("BREAKPOINTS_EDIT_CONFIRM_DECLINE"))) == MessageBoxResult.Yes;
                if (!confirmed)
                {
                    Notice(Text("BREAKPOINTS_EDIT_CONFIRM_REQUIRED"));
                    return;
                }
                if (draft.MethodChanged)
                {
                    consent |= BreakpointEditConsent.MethodChange;
                }
                if (draft.OriginChanged)
                {
                    consent |= BreakpointEditConsent.OriginChange;
                }
            }
            if (revision != _editRevision)
            {
                return;
            }
            if (_attached != null)
            {
                _editBusy = true;
                UpdateButtons();
                try
                {
                    Notice(await _attached.EditReleaseAsync(
                        row,
                        draft.Patch,
                        consent,
                        cancellationToken));
                }
                catch (OperationCanceledException)
                {
                    if (revision == _editRevision)
                    {
                        Notice(Text("BREAKPOINTS_EDIT_CANCELLED"));
                    }
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Editing a paused HTTP message failed: {exception}");
                    if (revision == _editRevision)
                    {
                        Notice(Text("BREAKPOINTS_EDIT_FAILED"));
                    }
                }
                finally
                {
                    if (revision == _editRevision)
                    {
                        _editBusy = false;
                        UpdateButtons();
                    }
                }
            }
        }

        private async Task BeginInlineEditAsync(BreakpointPauseRow row)
        {
            BreakpointEditTarget target = row.Operator.EditTarget;
            if (target == null)
            {
                return;
            }
            var identity = new BreakpointPauseIdentity(
                target.CaptureId,
                target.CaptureEpoch,
                row.Operator.RunId,
                row.Generation,
                row.PauseId,
                row.Revision);
            EndInlineEdit();
            long revision = ++_editRevision;
            _editCancellation = new CancellationTokenSource();
            CancellationToken cancellationToken = _editCancellation.Token;
            _editBusy = true;
            UpdateButtons();
            try
            {
                var snapshotRequest =
                    new BreakpointPauseSnapshotRequest(
                        target,
                        identity);
                OperationResult<BreakpointPauseSnapshot> result =
                    EditSnapshotLoader == null
                        ? await Task.Run(
                            () => new BreakpointPauseSnapshotOperation()
                                .ExecuteAsync(
                                    snapshotRequest,
                                    OperationContext.None,
                                    cancellationToken)
                                .GetAwaiter()
                                .GetResult(),
                            cancellationToken)
                        : await EditSnapshotLoader(
                            snapshotRequest,
                            cancellationToken);
                if (revision != _editRevision ||
                    !ReferenceEquals(PauseGrid.SelectedItem, row))
                {
                    return;
                }
                if (!result.Succeeded)
                {
                    Notice(
                        result.Diagnostics.Count == 0
                            ? result.Outcome.ToString()
                            : result.Diagnostics[0].Message);
                    return;
                }
                if (result.Value.Stage == BreakpointStage.Request &&
                    result.Value.RequestDestinationScopedIpv6)
                {
                    Notice(Text("BREAKPOINTS_EDIT_SCOPED_DESTINATION"));
                    return;
                }
                BreakpointEditSerializedDraft serialized =
                    EditSerializer == null
                        ? await Task.Run(
                            () => SerializeEdit(
                                result.Value,
                                row.Operator.Plan.RequestBeforeAutoResponder,
                                cancellationToken),
                            cancellationToken)
                        : await EditSerializer(
                            result.Value,
                            row.Operator.Plan.RequestBeforeAutoResponder,
                            cancellationToken);
                if (revision != _editRevision ||
                    !ReferenceEquals(PauseGrid.SelectedItem, row))
                {
                    return;
                }
                _editingRow = row;
                _editingSnapshot = result.Value;
                _replacementBody = null;
                EditPatchBox.Text = serialized.Json;
                EditBodyNotice.Visibility = serialized.BodyDisplayed
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                EditPanel.Visibility = Visibility.Visible;
                EditPatchBox.Focus();
                EditPatchBox.SelectAll();
            }
            catch (OperationCanceledException)
            {
                if (revision == _editRevision)
                {
                    Notice(Text("BREAKPOINTS_EDIT_CANCELLED"));
                }
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Preparing a breakpoint edit failed: {exception}");
                if (revision == _editRevision)
                {
                    Notice(Text("BREAKPOINTS_EDIT_FAILED"));
                }
            }
            finally
            {
                if (revision == _editRevision)
                {
                    _editBusy = false;
                    UpdateButtons();
                }
            }
        }

        private BreakpointEditUiDraft ReadInlineEdit()
        {
            if (_editingSnapshot == null)
            {
                return null;
            }
            OperationResult<BreakpointPatch> parsed;
            string json = EditPatchBox.Text;
            if (_replacementBody != null)
            {
                if (!TryInsertReplacementBody(
                        json,
                        _replacementBody,
                        out string patchedJson))
                {
                    Notice(Text("BREAKPOINTS_EDIT_PATCH_INVALID"));
                    return null;
                }
                json = patchedJson;
            }
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                parsed = BreakpointPatchFileReader.Read(stream, CancellationToken.None);
            }
            if (!parsed.Succeeded)
            {
                Notice(
                    parsed.Diagnostics.Count == 0
                        ? parsed.Outcome.ToString()
                        : parsed.Diagnostics[0].Message);
                return null;
            }

            BreakpointPatch patch = parsed.Value;
            if (_replacementBody != null)
            {
                if (!TryCreateReplacementBody(
                        _editingSnapshot,
                        patch,
                        _replacementBody.Bytes,
                        out BreakpointBodyPatch replacement))
                {
                    Notice(Text("BREAKPOINTS_EDIT_BODY_REPRESENTATION_REFUSED"));
                    return null;
                }
                patch = patch.Request != null
                    ? patch with
                    {
                        Request = patch.Request with
                        {
                            Body = replacement,
                        },
                    }
                    : patch with
                    {
                        Response = patch.Response with
                        {
                            Body = replacement,
                        },
                    };
            }
            BreakpointRequestPatch request = patch.Request;
            Uri target = null;
            if (request?.Target != null &&
                Uri.TryCreate(
                    request.Target,
                    UriKind.Absolute,
                    out target) &&
                ReplayDestination.IsScopedIpv6(target))
            {
                Notice(Text("REPLAY_DESTINATION_SCOPED_IPV6"));
                return null;
            }
            bool methodChanged = request?.Method != null &&
                !request.Method.Equals(
                    _editingSnapshot.Request.Method,
                    StringComparison.Ordinal);
            bool originChanged = target != null &&
                Uri.TryCreate(_editingSnapshot.Request.Target, UriKind.Absolute, out Uri original) &&
                !SameOrigin(target, original);
            return new(patch, methodChanged, originChanged);
        }

        private static bool TryCreateReplacementBody(
            BreakpointPauseSnapshot snapshot,
            BreakpointPatch patch,
            byte[] bytes,
            out BreakpointBodyPatch replacement)
        {
            replacement = null;
            BreakpointMessageSnapshot message =
                snapshot.Stage == BreakpointStage.Request
                    ? snapshot.Request
                    : snapshot.Response;
            BreakpointHeaderPatch headers =
                patch.Request?.Headers ??
                patch.Response?.Headers;
            ImmutableArray<string> mediaTypes =
                EffectiveHeaderValues(
                    message,
                    headers,
                    "Content-Type");
            ImmutableArray<string> encodings =
                EffectiveHeaderValues(
                    message,
                    headers,
                    "Content-Encoding");
            if (mediaTypes.Length > 1 || encodings.Length > 1)
            {
                return false;
            }
            bool omitContentType = mediaTypes.Length == 0;
            replacement = new(
                bytes,
                encodings.Length == 0
                    ? BreakpointBodyRepresentation.Identity
                    : BreakpointBodyRepresentation.Raw,
                omitContentType
                    ? null
                    : mediaTypes[0],
                encodings.Length == 0
                    ? null
                    : encodings[0],
                omitContentType);
            return true;
        }

        private static ImmutableArray<string> EffectiveHeaderValues(
            BreakpointMessageSnapshot message,
            BreakpointHeaderPatch patch,
            string name)
        {
            ImmutableArray<string> values =
                HeaderValues(message, name).ToImmutableArray();
            if (patch?.Remove?.Any(candidate =>
                    candidate.Equals(
                        name,
                        StringComparison.OrdinalIgnoreCase)) == true)
            {
                values = [];
            }
            foreach (BreakpointHeaderValue header in
                patch?.Set ??
                Array.Empty<BreakpointHeaderValue>())
            {
                if (header.Name.Equals(
                        name,
                        StringComparison.OrdinalIgnoreCase))
                {
                    values = header.Values;
                }
            }
            return values;
        }

        private static BreakpointEditSerializedDraft SerializeEdit(
            BreakpointPauseSnapshot snapshot,
            bool requestTargetEditable,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = new Dictionary<string, object>
            {
                ["version"] = 1,
            };
            bool bodyDisplayed;
            if (snapshot.Stage == BreakpointStage.Request)
            {
                root["request"] = RequestDocument(
                    snapshot.Request,
                    requestTargetEditable,
                    cancellationToken,
                    out bodyDisplayed);
            }
            else
            {
                root["response"] = ResponseDocument(
                    snapshot,
                    cancellationToken,
                    out bodyDisplayed);
            }
            return new(
                JsonSerializer.Serialize(root, s_editJson),
                bodyDisplayed);
        }

        private static Dictionary<string, object> RequestDocument(
            BreakpointMessageSnapshot request,
            bool targetEditable,
            CancellationToken cancellationToken,
            out bool bodyDisplayed)
        {
            var document = new Dictionary<string, object>();
            if (targetEditable)
            {
                document["method"] = request.Method;
                document["target"] = request.Target;
            }
            AddHeaders(document, "headers", request.Headers, request: true);
            bodyDisplayed = AddBody(document, request, cancellationToken);
            return document;
        }

        private static Dictionary<string, object> ResponseDocument(
            BreakpointPauseSnapshot snapshot,
            CancellationToken cancellationToken,
            out bool bodyDisplayed)
        {
            BreakpointMessageSnapshot response = snapshot.Response;
            var document = new Dictionary<string, object>
            {
                ["statusCode"] = response.StatusCode,
            };
            if (BreakpointEditUiPolicy.CanEditReason(ClientProtocol(snapshot.Request.Version)))
            {
                document["reason"] = response.Reason ?? string.Empty;
            }
            AddHeaders(document, "headers", response.Headers, request: false);
            AddHeaders(document, "trailers", response.Trailers, request: false);
            if (HasResponseBody(snapshot.Request.Method, response.StatusCode))
            {
                bodyDisplayed = AddBody(
                    document,
                    response,
                    cancellationToken);
            }
            else
            {
                bodyDisplayed = true;
            }
            return document;
        }

        private static void AddHeaders(
            IDictionary<string, object> document,
            string property,
            ImmutableArray<BreakpointHeaderValue> headers,
            bool request)
        {
            object[] values = headers
                .Where(header => EditableHeader(header.Name, request))
                .Select(header => (object)new Dictionary<string, object>
                {
                    ["name"] = header.Name,
                    ["values"] = header.Values.ToArray(),
                })
                .ToArray();
            if (values.Length != 0)
            {
                document[property] = new Dictionary<string, object>
                {
                    ["set"] = values,
                };
            }
        }

        private static bool AddBody(
            IDictionary<string, object> document,
            BreakpointMessageSnapshot message,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long base64Characters =
                ((long)message.Body.Length + 2) / 3 * 4;
            if (base64Characters > MaximumDisplayedBodyBase64Characters)
            {
                return false;
            }
            string mediaType = HeaderValues(message, "Content-Type").FirstOrDefault() ??
                "application/octet-stream";
            string[] encodings = HeaderValues(message, "Content-Encoding").ToArray();
            if (encodings.Length > 1)
            {
                return false;
            }
            var body = new Dictionary<string, object>
            {
                ["representation"] = encodings.Length == 0 ? "identity" : "raw",
                ["mediaType"] = mediaType,
                ["base64"] = Convert.ToBase64String(message.Body.AsSpan()),
            };
            cancellationToken.ThrowIfCancellationRequested();
            if (encodings.Length == 1)
            {
                body["contentEncoding"] = encodings[0];
            }
            document["body"] = body;
            return true;
        }

        private static IEnumerable<string> HeaderValues(
            BreakpointMessageSnapshot message,
            string name) =>
            message.Headers
                .Where(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(header => header.Values);

        private static bool EditableHeader(string name, bool request)
        {
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Trailer", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Via", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return !request ||
                !name.Equals("Host", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("Cookie2", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasResponseBody(string method, int? status) =>
            status is >= 200 and not 204 and not 205 and not 304 &&
            !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

        private static Version ClientProtocol(string value)
        {
            const string Prefix = "HTTP/";
            string versionText = value?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true
                ? value[Prefix.Length..]
                : null;
            if (versionText != null && !versionText.Contains('.'))
            {
                versionText += ".0";
            }
            return Version.TryParse(versionText, out Version version)
                ? version
                : new Version(1, 1);
        }

        private static bool SameOrigin(Uri left, Uri right) =>
            left.Scheme.Equals(right.Scheme, StringComparison.OrdinalIgnoreCase) &&
            left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            left.Port == right.Port;

        private async void ReplaceBody_Click(object sender, RoutedEventArgs e)
        {
            BreakpointPauseSnapshot snapshot = _editingSnapshot;
            long revision = _editRevision;
            CancellationToken cancellationToken =
                _editCancellation?.Token ??
                CancellationToken.None;
            bool busy = false;
            if (snapshot == null || _editBusy || !CanReplaceBody(snapshot))
            {
                return;
            }
            if (!ValidPatchText(EditPatchBox.Text))
            {
                Notice(Text("BREAKPOINTS_EDIT_PATCH_INVALID"));
                return;
            }
            try
            {
                string path = EditBodyFilePath?.Invoke();
                if (revision != _editRevision ||
                    !ReferenceEquals(snapshot, _editingSnapshot))
                {
                    return;
                }
                if (path == null)
                {
                    var dialog = new OpenFileDialog
                    {
                        CheckFileExists = true,
                        Multiselect = false,
                        Title = Text("BREAKPOINTS_EDIT_REPLACE_BODY"),
                    };
                    if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                    {
                        return;
                    }
                    path = dialog.FileName;
                    if (revision != _editRevision ||
                        !ReferenceEquals(snapshot, _editingSnapshot))
                    {
                        return;
                    }
                }
                if (!ValidPatchText(EditPatchBox.Text))
                {
                    Notice(Text("BREAKPOINTS_EDIT_PATCH_INVALID"));
                    return;
                }
                long maximum = Math.Min(
                    snapshot.AvailableReplacementBytes,
                    int.MaxValue);
                if (maximum < 1)
                {
                    Notice(Text("BREAKPOINTS_EDIT_BODY_TOO_LARGE"));
                    return;
                }
                _editBusy = true;
                busy = true;
                UpdateButtons();
                int maximumBytes = checked((int)maximum);
                byte[] bytes = EditBodyReader == null
                    ? await Task.Run(
                        () => LocalInputFile.ReadBoundedBytes(
                            path,
                            maximumBytes,
                            cancellationToken),
                        cancellationToken)
                    : await EditBodyReader(
                        path,
                        maximumBytes,
                        cancellationToken);
                if (revision != _editRevision ||
                    !ReferenceEquals(snapshot, _editingSnapshot))
                {
                    return;
                }
                if (!ValidPatchText(EditPatchBox.Text) ||
                    !TryRemoveDisplayedBody())
                {
                    Notice(Text("BREAKPOINTS_EDIT_PATCH_INVALID"));
                    return;
                }
                _replacementBody = new(
                    bytes,
                    BreakpointBodyRepresentation.Identity,
                    "application/octet-stream");
                EditBodyNotice.Text = Text("BREAKPOINTS_EDIT_REPLACEMENT_SELECTED");
                EditBodyNotice.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException)
            {
                if (revision == _editRevision)
                {
                    Notice(Text("BREAKPOINTS_EDIT_CANCELLED"));
                }
            }
            catch (InvalidDataException)
            {
                if (revision == _editRevision)
                {
                    Notice(Text("BREAKPOINTS_EDIT_BODY_TOO_LARGE"));
                }
            }
            catch (Exception exception) when (
                exception is IOException or
                UnauthorizedAccessException or
                System.Security.SecurityException or
                ArgumentException or
                NotSupportedException)
            {
                if (revision == _editRevision)
                {
                    Notice(Text("BREAKPOINTS_EDIT_BODY_UNREADABLE"));
                }
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Replacing a breakpoint body failed: {exception}");
                if (revision == _editRevision)
                {
                    Notice(Text("BREAKPOINTS_EDIT_FAILED"));
                }
            }
            finally
            {
                if (busy && revision == _editRevision)
                {
                    _editBusy = false;
                    UpdateButtons();
                }
            }
        }

        private static bool ValidPatchText(string json)
        {
            if (!TryInsertReplacementBody(
                    json,
                    s_replacementPlaceholder,
                    out string patched))
            {
                return false;
            }
            try
            {
                using var stream = new MemoryStream(
                    Encoding.UTF8.GetBytes(patched));
                return BreakpointPatchFileReader.Read(
                    stream,
                    CancellationToken.None).Succeeded;
            }
            catch (Exception exception) when (
                !ExceptionUtilities.IsFatal(exception))
            {
                return false;
            }
        }

        private static bool TryInsertReplacementBody(
            string json,
            BreakpointBodyPatch replacement,
            out string patched)
        {
            patched = null;
            try
            {
                if (JsonNode.Parse(json) is not JsonObject root)
                {
                    return false;
                }
                JsonObject message = root["request"] as JsonObject ??
                    root["response"] as JsonObject;
                if (message == null)
                {
                    return false;
                }
                var body = new JsonObject
                {
                    ["representation"] =
                        replacement.Representation ==
                            BreakpointBodyRepresentation.Identity
                                ? "identity"
                                : "raw",
                    ["mediaType"] = replacement.MediaType,
                    ["base64"] = string.Empty,
                };
                if (replacement.ContentEncoding != null)
                {
                    body["contentEncoding"] =
                        replacement.ContentEncoding;
                }
                message["body"] = body;
                patched = root.ToJsonString(s_editJson);
                return true;
            }
            catch (Exception exception) when (
                !ExceptionUtilities.IsFatal(exception))
            {
                return false;
            }
        }

        private bool TryRemoveDisplayedBody()
        {
            JsonObject root;
            try
            {
                root = JsonNode.Parse(EditPatchBox.Text) as JsonObject;
            }
            catch (Exception exception) when (
                !ExceptionUtilities.IsFatal(exception))
            {
                return false;
            }
            JsonObject message = root?["request"] as JsonObject ??
                root?["response"] as JsonObject;
            if (message == null)
            {
                return false;
            }
            message.Remove("body");
            EditPatchBox.Text = root.ToJsonString(s_editJson);
            return true;
        }

        private static bool CanReplaceBody(BreakpointPauseSnapshot snapshot)
        {
            if (snapshot.Stage == BreakpointStage.Request)
            {
                return !string.Equals(
                    snapshot.Request.Method,
                    "HEAD",
                    StringComparison.OrdinalIgnoreCase);
            }
            return HasResponseBody(
                snapshot.Request.Method,
                snapshot.Response.StatusCode);
        }

        private void EndInlineEdit()
        {
            _editRevision++;
            _editCancellation?.Cancel();
            _editCancellation?.Dispose();
            _editCancellation = null;
            _editBusy = false;
            _editingRow = null;
            _editingSnapshot = null;
            _replacementBody = null;
            EditPatchBox.Text = string.Empty;
            EditBodyNotice.Text = Text("BREAKPOINTS_EDIT_BODY_NOT_DISPLAYED");
            EditBodyNotice.Visibility = Visibility.Collapsed;
            EditPanel.Visibility = Visibility.Collapsed;
        }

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

        private void PauseGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(PauseGrid.SelectedItem, _editingRow))
            {
                EndInlineEdit();
            }
            UpdateButtons();
        }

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
