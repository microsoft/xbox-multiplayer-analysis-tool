// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture.Models
{
    // UI-thread presenter; background changes are posted and an unshowable run is revoked.
    public sealed class BreakpointsPresenter : INotifyPropertyChanged
    {
        private static readonly ConditionalWeakTable<WebServiceDeviceCaptureController, BreakpointsPresenter> s_presenters =
            new();

        // Notify only changed properties so live regions do not repeat unchanged text.
        private static readonly (string Name, Func<BreakpointsPresenter, object> Read)[] s_published =
        {
            (nameof(IsSupported), presenter => presenter.IsSupported),
            (nameof(IsUnsupported), presenter => presenter.IsUnsupported),
            (nameof(UnsupportedText), presenter => presenter.UnsupportedText),
            (nameof(IsSetupEnabled), presenter => presenter.IsSetupEnabled),
            (nameof(CanEditLocalTest), presenter => presenter.CanEditLocalTest),
            (nameof(DraftLocalTest), presenter => presenter.DraftLocalTest),
            (nameof(DraftPause), presenter => presenter.DraftPause),
            (nameof(DraftPlan), presenter => presenter.DraftPlan),
            (nameof(CanEditPlan), presenter => presenter.CanEditPlan),
            (nameof(DraftStageIndex), presenter => presenter.DraftStageIndex),
            (nameof(DraftUrl), presenter => presenter.DraftUrl),
            (nameof(DraftMatchModeIndex), presenter => presenter.DraftMatchModeIndex),
            (nameof(DraftComparisonIndex), presenter => presenter.DraftComparisonIndex),
            (nameof(DraftMethod), presenter => presenter.DraftMethod),
            (nameof(DraftRequestStage), presenter => presenter.DraftRequestStage),
            (nameof(DraftMockStage), presenter => presenter.DraftMockStage),
            (nameof(DraftForwardedStage), presenter => presenter.DraftForwardedStage),
            (nameof(DraftStatusCodes), presenter => presenter.DraftStatusCodes),
            (nameof(DraftAnyHttpOrigin), presenter => presenter.DraftAnyHttpOrigin),
            (nameof(IsDirty), presenter => presenter.IsDirty),
            (nameof(CanApply), presenter => presenter.CanApply),
            (nameof(CanRevert), presenter => presenter.CanRevert),
            (nameof(DraftStateText), presenter => presenter.DraftStateText),
            (nameof(CommittedText), presenter => presenter.CommittedText),
            (nameof(ArmsNextStart), presenter => presenter.ArmsNextStart),
            (nameof(IsArmed), presenter => presenter.IsArmed),
            (nameof(IsRevoked), presenter => presenter.IsRevoked),
            (nameof(HeaderText), presenter => presenter.HeaderText),
            (nameof(IndicatorText), presenter => presenter.IndicatorText),
            (nameof(HasIndicator), presenter => presenter.HasIndicator),
            (nameof(IndicatorToolTip), presenter => presenter.IndicatorToolTip),
            (nameof(StatusText), presenter => presenter.StatusText),
            (nameof(QueueText), presenter => presenter.QueueText),
            (nameof(OriginNoteText), presenter => presenter.OriginNoteText),
            (nameof(HasOriginNote), presenter => presenter.HasOriginNote),
            (nameof(CanDecideAll), presenter => presenter.CanDecideAll),
            (nameof(ResumeAllText), presenter => presenter.ResumeAllText),
            (nameof(AbortAllText), presenter => presenter.AbortAllText),
        };

        private readonly WebServiceDeviceCaptureController _controller;
        // Owning UI thread and synchronization context.
        private readonly int _ownerThread;
        private readonly SynchronizationContext _owner;
        private readonly ObservableCollection<BreakpointPauseRow> _rows = new();
        private readonly HashSet<Guid> _decided = new();
        private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);
        private BreakpointSettingsSnapshot _settings;
        private BreakpointConfiguration _committed;
        private long _rowsGeneration;

        [TestSeam]
        internal Func<
            BreakpointEditDecisionRequest,
            CancellationToken,
            Task<OperationResult<BreakpointEditDecisionResult>>>
            EditOperation { get; set; }
        private int _refreshPosted;
        private bool _running;
        private bool _transitioning;
        private bool _pendingPort;
        private bool _supported;
        private bool _readOnly;
        private bool _applying;
        private bool _draftLocalTest;
        private bool _draftPause;
        private bool _draftPlan;
        private int _draftStageIndex;
        private string _draftUrl = string.Empty;
        private int _draftMatchModeIndex;
        private int _draftComparisonIndex;
        private string _draftMethod = "GET";
        private bool _draftRequestStage = true;
        private bool _draftMockStage;
        private bool _draftForwardedStage;
        private string _draftStatusCodes = string.Empty;
        private int _draftScopeIndex;
        private string _notice;

        private BreakpointsPresenter(WebServiceDeviceCaptureController controller)
        {
            _controller = controller;
            _ownerThread = Environment.CurrentManagedThreadId;
            _owner = SynchronizationContext.Current;
            _settings = controller.Breakpoints.Snapshot();
            Rows = new ReadOnlyObservableCollection<BreakpointPauseRow>(_rows);
            controller.PropertyChanged += Controller_PropertyChanged;
            controller.Breakpoints.PropertyChanged += Settings_PropertyChanged;
            RefreshSafely();
        }

        public event PropertyChangedEventHandler PropertyChanged;

        // Brackets row changes so the view can preserve selection and focus.
        internal event Action Reconciling;
        internal event Action Reconciled;

        // Pending notice produced outside a direct user action.
        internal event Action Noticed;

        public ReadOnlyObservableCollection<BreakpointPauseRow> Rows { get; }

        public bool IsSupported => _supported;

        public bool IsUnsupported => !_supported;

        public string UnsupportedText => _supported
            ? string.Empty
            : Text(_readOnly ? "BREAKPOINTS_UNSUPPORTED_READ_ONLY" : "BREAKPOINTS_UNSUPPORTED_DEVICE");

        // Editing is allowed only while stopped and unarmed.
        public bool IsSetupEnabled => _supported && !_running && !_transitioning && _settings.Operator == null && !_applying;

        public bool CanEditLocalTest => IsSetupEnabled && !_draftPause;

        public bool DraftLocalTest
        {
            get => _draftLocalTest;
            set
            {
                if (_draftLocalTest == value || (!value && _draftPause))
                {
                    return;
                }
                _draftLocalTest = value;
                Publish();
            }
        }

        public bool DraftPause
        {
            get => _draftPause;
            set
            {
                if (_draftPause == value)
                {
                    return;
                }
                _draftPause = value;
                _draftLocalTest |= value;
                Publish();
            }
        }

        public bool DraftPlan
        {
            get => _draftPlan;
            set
            {
                if (_draftPlan == value)
                {
                    return;
                }
                _draftPlan = value;
                if (value)
                {
                    _draftRequestStage = StageAt(_draftStageIndex) == BreakpointStage.Request;
                    _draftMockStage = StageAt(_draftStageIndex) == BreakpointStage.MockResponse;
                    _draftForwardedStage = StageAt(_draftStageIndex) == BreakpointStage.OriginResponse;
                    _draftStageIndex = PlanStageIndex(DraftStages);
                }
                else
                {
                    _draftStageIndex = StageIndex(
                        _draftRequestStage ? BreakpointStage.Request :
                        _draftMockStage ? BreakpointStage.MockResponse : BreakpointStage.OriginResponse);
                }
                Publish();
            }
        }

        public bool CanEditPlan => IsSetupEnabled && _draftPlan;

        // Indices 0-2 are Exact loopback URL stages; 3-5 are Match rule presets; -1 is a custom stage set.
        public int DraftStageIndex
        {
            get => _draftStageIndex;
            set
            {
                int index = Math.Clamp(value, -1, 5);
                if (_draftStageIndex == index)
                {
                    return;
                }
                _draftStageIndex = index;
                if (index >= 3)
                {
                    _draftPlan = true;
                    _draftRequestStage = true;
                    _draftMockStage = index is 3 or 5;
                    _draftForwardedStage = index is 4 or 5;
                }
                else if (index >= 0)
                {
                    _draftPlan = false;
                }
                Publish();
            }
        }

        public string DraftUrl
        {
            get => _draftUrl;
            set
            {
                string url = value ?? string.Empty;
                if (string.Equals(_draftUrl, url, StringComparison.Ordinal))
                {
                    return;
                }
                _draftUrl = url;
                Publish();
            }
        }

        public int DraftMatchModeIndex
        {
            get => _draftMatchModeIndex;
            set
            {
                int index = Math.Clamp(value, 0, 4);
                if (_draftMatchModeIndex == index)
                {
                    return;
                }
                _draftMatchModeIndex = index;
                Publish();
            }
        }

        public int DraftComparisonIndex
        {
            get => _draftComparisonIndex;
            set
            {
                int index = Math.Clamp(value, 0, 2);
                if (_draftComparisonIndex == index)
                {
                    return;
                }
                _draftComparisonIndex = index;
                Publish();
            }
        }

        public string DraftMethod
        {
            get => _draftMethod;
            set => SetDraftText(ref _draftMethod, value);
        }

        public bool DraftRequestStage
        {
            get => _draftRequestStage;
            set => SetDraftFlag(ref _draftRequestStage, value);
        }

        public bool DraftMockStage
        {
            get => _draftMockStage;
            set => SetDraftFlag(ref _draftMockStage, value);
        }

        public bool DraftForwardedStage
        {
            get => _draftForwardedStage;
            set => SetDraftFlag(ref _draftForwardedStage, value);
        }

        public string DraftStatusCodes
        {
            get => _draftStatusCodes;
            set => SetDraftText(ref _draftStatusCodes, value);
        }

        public bool DraftAnyHttpOrigin
        {
            get => _draftScopeIndex == 1;
            set
            {
                int index = value ? 1 : 0;
                if (_draftScopeIndex == index)
                {
                    return;
                }
                _draftScopeIndex = index;
                Publish();
            }
        }

        public bool IsDirty => DiffersFrom(_settings.Configuration);

        public bool CanApply => IsSetupEnabled && IsDirty;

        public bool CanRevert => CanApply;

        public string DraftStateText => CanApply ? Text("BREAKPOINTS_DRAFT_UNAPPLIED") : string.Empty;

        public string CommittedText
        {
            get
            {
                if (!_supported)
                {
                    return string.Empty;
                }
                BreakpointConfiguration committed = _settings.Configuration;
                if (committed.CanArm)
                {
                    if (committed.Plan != null)
                    {
                        return Text(
                            "BREAKPOINTS_COMMITTED_PLAN",
                            committed.Plan.Matcher.Pattern,
                            StagesText(committed.Plan.Stages),
                            ScopeText(committed.Plan.Scope));
                    }
                    return Text(committed.Target.Stage switch
                    {
                        BreakpointStage.OriginResponse => "BREAKPOINTS_COMMITTED_ORIGIN",
                        BreakpointStage.MockResponse => "BREAKPOINTS_COMMITTED_MOCK",
                        _ => "BREAKPOINTS_COMMITTED_REQUEST",
                    }, committed.Target.Url);
                }
                return Text(committed.LocalTestCapture ? "BREAKPOINTS_COMMITTED_LOCAL" : "BREAKPOINTS_COMMITTED_OFF");
            }
        }

        // A port-change start deliberately does not arm breakpoints.
        public bool ArmsNextStart =>
            _controller.IsBreakpointConfigurationEligible(_settings.Configuration) && !_running && !_pendingPort;

        public bool IsArmed => _settings.IsArmed;

        public bool IsRevoked => _settings.Operator != null && _settings.IsRevoked;

        public string HeaderText =>
            IsRevoked ? Text("BREAKPOINTS_HEADER_REVOKED") :
            IsArmed && _rows.Count > 0 ? Text("BREAKPOINTS_HEADER_PAUSED", _rows.Count) :
            IsArmed ? Text("BREAKPOINTS_HEADER_ARMED") :
            Text("BREAKPOINTS_TITLE");

        public string IndicatorText =>
            IsRevoked ? Text("BREAKPOINTS_INDICATOR_REVOKED") :
            IsArmed && _rows.Count > 0 ? Text("BREAKPOINTS_INDICATOR_PAUSED", _rows.Count) :
            IsArmed ? Text("BREAKPOINTS_INDICATOR_ARMED") :
            _supported && _settings.Configuration.LocalTestCapture ? Text("BREAKPOINTS_INDICATOR_LOCAL") :
            string.Empty;

        public bool HasIndicator => IndicatorText.Length > 0;

        public string IndicatorToolTip =>
            IsRevoked || IsArmed ? Text("BREAKPOINTS_INDICATOR_TIP") :
            HasIndicator ? Text("BREAKPOINTS_INDICATOR_LOCAL_TIP") :
            string.Empty;

        // Live state excludes per-second countdown changes.
        public string StatusText
        {
            get
            {
                if (!_supported)
                {
                    return string.Empty;
                }
                BreakpointOperator run = _settings.Operator;
                if (run != null && _settings.IsRevoked)
                {
                    return run.Target == null
                        ? Text("BREAKPOINTS_STATUS_REVOKED_PLAN", run.Plan.Matcher.Pattern)
                        : Text(run.Stage == BreakpointStage.OriginResponse
                            ? "BREAKPOINTS_STATUS_REVOKED_ORIGIN"
                            : "BREAKPOINTS_STATUS_REVOKED", run.Target.Url);
                }
                if (run != null)
                {
                    if (run.Target == null)
                    {
                        return Text(
                            "BREAKPOINTS_STATUS_ARMED_PLAN",
                            run.Plan.Matcher.Pattern,
                            StagesText(run.Stages),
                            _settings.ListeningEndpoint);
                    }
                    return Text(run.Stage switch
                    {
                        BreakpointStage.OriginResponse => "BREAKPOINTS_STATUS_ARMED_ORIGIN",
                        BreakpointStage.MockResponse => "BREAKPOINTS_STATUS_ARMED_MOCK",
                        _ => "BREAKPOINTS_STATUS_ARMED_REQUEST",
                    }, run.Target.Url, _settings.ListeningEndpoint);
                }
                return Text(
                    _transitioning ? "BREAKPOINTS_STATUS_TRANSITIONING" :
                    _running ? "BREAKPOINTS_STATUS_UNARMED" :
                    GatewayScopeRequired(_settings.Configuration) ? "BREAKPOINTS_STATUS_GATEWAY_SCOPE_REQUIRED" :
                    !_controller.IsBreakpointConfigurationEligible(_settings.Configuration)
                        ? "BREAKPOINTS_STATUS_STOPPED" :
                    _pendingPort ? "BREAKPOINTS_STATUS_STOPPED_PORT" :
                    "BREAKPOINTS_STATUS_STOPPED_ARMS");
            }
        }

        // A full queue announces that later matches receive 503.
        public string QueueText =>
            !IsArmed ? string.Empty :
            _rows.Count == 0 ? Text("BREAKPOINTS_PAUSED_NONE") :
            _rows.Count >= _settings.Operator.Capacity ? Text("BREAKPOINTS_PAUSED_FULL", _rows.Count) :
            Counted("BREAKPOINTS_PAUSED", _rows.Count);

        public bool HasOriginNote =>
            IsArmed && _rows.Any(row => row.Stage == BreakpointStage.OriginResponse);

        public string OriginNoteText => HasOriginNote ? Text("BREAKPOINTS_ORIGIN_NOTE") : string.Empty;

        public bool CanDecideAll => IsArmed && _rows.Count > 0;

        public string ResumeAllText => Text("BREAKPOINTS_RESUME_ALL", _rows.Count);

        public string AbortAllText => Text("BREAKPOINTS_ABORT_ALL", _rows.Count);

        internal BreakpointStage? RunStage => _settings.Operator?.Target?.Stage;

        // UI-thread lazy presenter.
        internal static BreakpointsPresenter For(WebServiceDeviceCaptureController controller)
        {
            ArgumentNullException.ThrowIfNull(controller);
            return s_presenters.GetValue(controller, key => new BreakpointsPresenter(key));
        }

        // Refresh failure propagates so an unshowable run can be revoked.
        internal void Refresh()
        {
            VerifyAccess();
            _settings = _controller.Breakpoints.Snapshot();
            _running = _controller.IsRunning;
            _transitioning = _controller.IsTransitioning;
            _pendingPort = _controller.HasPendingPort;
            _supported = _controller.SupportsBreakpoints;
            _readOnly = _controller.IsReadOnlyCapture;
            Reconcile();
            KeepDraftCurrent();
            Publish();
        }

        // Notices wait until a view can announce them.
        internal string TakeNotice()
        {
            VerifyAccess();
            string notice = _notice;
            _notice = null;
            return notice;
        }

        internal void Tick()
        {
            foreach (BreakpointPauseRow row in _rows)
            {
                row.Tick();
            }
        }

        internal (BreakpointApplyOutcome Outcome, string Message) Apply()
        {
            VerifyAccess();
            if (!CanApply)
            {
                return (BreakpointApplyOutcome.None, null);
            }
            string pattern = _draftUrl.Trim();
            BreakpointTarget target = null;
            BreakpointPlan plan = null;
            if (_draftPlan && (_draftPause || pattern.Length > 0))
            {
                BreakpointPlan committedPlan = _settings.Configuration.Plan;
                if (committedPlan != null &&
                    string.Equals(pattern, committedPlan.Matcher.Pattern, StringComparison.Ordinal) &&
                    !PlanDiffers(committedPlan))
                {
                    plan = committedPlan;
                }
                else
                {
                    try
                    {
                        var spec = new BreakpointPlanSpec(
                            1,
                            ScopeAt(_draftScopeIndex),
                            new(
                                new(
                                    pattern,
                                    _draftMethod.Trim(),
                                    MatchModeAt(_draftMatchModeIndex),
                                    ComparisonAt(_draftComparisonIndex)),
                                DraftStages,
                                ParseStatusCodes(_draftStatusCodes)));
                        plan = CompileBreakpointPlanOperation.Compile(spec);
                    }
                    catch (ArgumentException)
                    {
                        return (BreakpointApplyOutcome.PlanRefused, Text("BREAKPOINTS_PLAN_INVALID"));
                    }
                }
            }
            else if (!_draftPlan)
            {
                if (pattern.Length > 0 && !BreakpointTarget.TryCreate(pattern, StageAt(_draftStageIndex), out target))
                {
                    return (BreakpointApplyOutcome.UrlRefused, Text("BREAKPOINTS_URL_INVALID"));
                }
                if (_draftPause && target == null)
                {
                    return (BreakpointApplyOutcome.UrlRefused, Text("BREAKPOINTS_URL_REQUIRED"));
                }
            }
            var configuration = new BreakpointConfiguration(_draftLocalTest || _draftPause, _draftPause, target, plan);
            string failure = null;
            _applying = true;
            try
            {
                _controller.ApplyBreakpointConfiguration(configuration);
            }
            catch (CapturePrerequisiteException exception) when (
                exception.Failure == CaptureOperationFailure.BreakpointsUnavailable)
            {
                if (GatewayScopeRequired(configuration))
                {
                    failure = Text("BREAKPOINTS_APPLY_GATEWAY_SCOPE_REQUIRED");
                }
                else
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"Applying the breakpoint setup failed: {exception}");
                    failure = Text("BREAKPOINTS_APPLY_FAILED");
                }
            }
            catch (InvalidOperationException)
            {
                failure = Text("BREAKPOINTS_APPLY_BUSY");
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Applying the breakpoint setup failed: {ex}");
                failure = Text("BREAKPOINTS_APPLY_FAILED");
            }
            finally
            {
                _applying = false;
            }

            // Observer failure cannot undo an applied configuration.
            BreakpointConfiguration applied = _controller.Breakpoints.Configuration;
            if (applied.Equals(configuration))
            {
                _committed = applied;
                SetDraft(applied);
                failure = null;
            }
            RefreshSafely();
            return failure == null
                ? (BreakpointApplyOutcome.Applied,
                    Text(configuration.CanArm ? "BREAKPOINTS_APPLIED_PAUSING" : "BREAKPOINTS_APPLIED"))
                : (BreakpointApplyOutcome.Failed, failure);
        }

        internal void Revert()
        {
            VerifyAccess();
            if (!CanRevert)
            {
                return;
            }
            SetDraft(_settings.Configuration);
            Publish();
        }

        internal string Decide(BreakpointPauseRow row, bool resume)
        {
            ArgumentNullException.ThrowIfNull(row);
            VerifyAccess();
            BreakpointDecisionStatus status = BreakpointDecisionOperation.Decide(
                new BreakpointDecisionRequest(row.Operator, row.Generation, row.PauseId, resume), CancellationToken.None).Value;
            if (status is BreakpointDecisionStatus.Accepted or BreakpointDecisionStatus.NotPending)
            {
                // Remove a decided row immediately.
                _decided.Add(row.PauseId);
            }
            string text = status switch
            {
                BreakpointDecisionStatus.Accepted => Text(row.Stage switch
                {
                    BreakpointStage.Request => resume ? "BREAKPOINTS_RESUMED_REQUEST" : "BREAKPOINTS_ABORTED_REQUEST",
                    BreakpointStage.OriginResponse => resume ? "BREAKPOINTS_RESUMED_RESPONSE" : "BREAKPOINTS_ABORTED_ORIGIN",
                    _ => resume ? "BREAKPOINTS_RESUMED_RESPONSE" : "BREAKPOINTS_ABORTED_MOCK",
                }, row.RequestNumber),
                BreakpointDecisionStatus.RunEnded => Text(row.Operator.IsRevoked
                    ? "BREAKPOINTS_DECISION_REVOKED"
                    : "BREAKPOINTS_DECISION_RUN_ENDED", row.RequestNumber),
                _ => Text("BREAKPOINTS_DECISION_NOT_PENDING", row.RequestNumber),
            };
            RefreshSafely();
            return text;
        }

        internal async Task<string> EditReleaseAsync(
            BreakpointPauseRow row,
            BreakpointPatch patch,
            BreakpointEditConsent consent,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(row);
            ArgumentNullException.ThrowIfNull(patch);
            VerifyAccess();
            BreakpointEditTarget target = row.Operator.EditTarget;
            var request = new BreakpointEditDecisionRequest(
                target,
                target == null
                    ? null
                    : new(
                        target.CaptureId,
                        target.CaptureEpoch,
                        row.Operator.RunId,
                        row.Generation,
                        row.PauseId,
                        row.Revision),
                patch,
                consent,
                BreakpointEditActor.Desktop);
            OperationResult<BreakpointEditDecisionResult> result =
                EditOperation == null
                    ? await Task.Run(
                        () => BreakpointEditDecisionOperation.Edit(
                            request,
                            cancellationToken),
                        cancellationToken)
                    : await EditOperation(
                        request,
                        cancellationToken);
            VerifyAccess();
            if (result.Value?.Status is BreakpointEditDecisionStatus.Accepted or
                BreakpointEditDecisionStatus.NotPending)
            {
                _decided.Add(row.PauseId);
            }
            RefreshSafely();
            return result.Succeeded
                ? Text("BREAKPOINTS_EDIT_ACCEPTED", row.RequestNumber)
                : Text(
                    "BREAKPOINTS_EDIT_REFUSED",
                    row.RequestNumber,
                    result.Diagnostics.Count == 0
                        ? result.Value?.Status.ToString()
                        : result.Diagnostics[0].Message);
        }

        internal string DecideAll(bool resume)
        {
            VerifyAccess();
            BreakpointOperator run = _settings.Operator;
            if (run == null)
            {
                RefreshSafely();
                return Text("BREAKPOINTS_BATCH_RUN_ENDED");
            }
            var snapshot = new BreakpointOperatorView(
                run.Generation,
                _settings.View?.Version ?? -1,
                Array.AsReadOnly(_rows.Select(row => row.Pause).ToArray()));
            OperationResult<BreakpointBatchDecisionResult> result =
                BreakpointBatchDecisionOperation.Decide(new(run, snapshot, resume), CancellationToken.None);
            if (result.Outcome == OperationOutcome.PrerequisiteMissing)
            {
                RefreshSafely();
                return Text("BREAKPOINTS_BATCH_RUN_ENDED");
            }

            int accepted = 0;
            foreach (BreakpointBatchDecisionItem item in result.Value.Items)
            {
                if (item.Status == BreakpointDecisionStatus.Accepted)
                {
                    accepted++;
                }
                if (item.Status is BreakpointDecisionStatus.Accepted or BreakpointDecisionStatus.NotPending)
                {
                    _decided.Add(item.PauseId);
                }
            }
            int skipped = result.Value.Items.Count - accepted;
            RefreshSafely();
            return Text(resume ? "BREAKPOINTS_BATCH_RESUMED" : "BREAKPOINTS_BATCH_ABORTED", accepted, skipped);
        }

        internal static BreakpointStage StageAt(int index) => index switch
        {
            1 => BreakpointStage.OriginResponse,
            2 => BreakpointStage.MockResponse,
            _ => BreakpointStage.Request,
        };

        internal static int StageIndex(BreakpointStage stage) => stage switch
        {
            BreakpointStage.OriginResponse => 1,
            BreakpointStage.MockResponse => 2,
            _ => 0,
        };

        internal static HttpRequestMatchMode MatchModeAt(int index) => index switch
        {
            1 => HttpRequestMatchMode.Exact,
            2 => HttpRequestMatchMode.Contains,
            3 => HttpRequestMatchMode.Not,
            4 => HttpRequestMatchMode.Regex,
            _ => HttpRequestMatchMode.Glob,
        };

        internal static int MatchModeIndex(HttpRequestMatchMode mode) => mode switch
        {
            HttpRequestMatchMode.Exact => 1,
            HttpRequestMatchMode.Contains => 2,
            HttpRequestMatchMode.Not => 3,
            HttpRequestMatchMode.Regex => 4,
            _ => 0,
        };

        internal static HttpRequestMatchComparison ComparisonAt(int index) => index switch
        {
            1 => HttpRequestMatchComparison.Ordinal,
            2 => HttpRequestMatchComparison.OrdinalIgnoreCase,
            _ => HttpRequestMatchComparison.Native,
        };

        internal static int ComparisonIndex(HttpRequestMatchComparison comparison) => comparison switch
        {
            HttpRequestMatchComparison.Ordinal => 1,
            HttpRequestMatchComparison.OrdinalIgnoreCase => 2,
            _ => 0,
        };

        internal static BreakpointTargetScope ScopeAt(int index) =>
            index == 1 ? BreakpointTargetScope.AnyHttpOrigin : BreakpointTargetScope.LoopbackOnly;

        internal static int ScopeIndex(BreakpointTargetScope scope) =>
            scope == BreakpointTargetScope.AnyHttpOrigin ? 1 : 0;

        internal static string StageName(BreakpointStage stage) => Text(stage switch
        {
            BreakpointStage.OriginResponse => "BREAKPOINTS_STAGE_ORIGIN",
            BreakpointStage.MockResponse => "BREAKPOINTS_STAGE_MOCK",
            _ => "BREAKPOINTS_STAGE_REQUEST",
        });

        internal static string Text(string key, params object[] args) => Localization.GetLocalizedString(key, args);

        internal static string Counted(string key, int count) => count == 1 ? Text(key + "_ONE") : Text(key, count);

        private void Settings_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (IsOwnerThread)
            {
                Refresh();
            }
            else
            {
                PostRefresh();
            }
        }

        private void Controller_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.PropertyName) &&
                e.PropertyName is not (nameof(WebServiceDeviceCaptureController.IsRunning)
                    or nameof(WebServiceDeviceCaptureController.IsTransitioning)
                    or nameof(WebServiceDeviceCaptureController.HasPendingPort)
                    or WebServiceDeviceCaptureController.BreakpointConfigurationChanged
                    or WebServiceDeviceCaptureController.GatewayConfigurationChanged))
            {
                return;
            }
            if (IsOwnerThread)
            {
                RefreshSafely();
            }
            else
            {
                PostRefresh();
            }
        }

        private bool IsOwnerThread => Environment.CurrentManagedThreadId == _ownerThread;

        private void VerifyAccess()
        {
            if (!IsOwnerThread)
            {
                throw new InvalidOperationException("The breakpoints presenter is used only on the UI thread that made it.");
            }
        }

        // Coalesce refreshes on the UI thread; failure to post revokes the run.
        private void PostRefresh()
        {
            if (Interlocked.Exchange(ref _refreshPosted, 1) != 0)
            {
                return;
            }
            try
            {
                if (_owner == null)
                {
                    throw new InvalidOperationException("The breakpoints presenter has no UI thread to post changes to.");
                }
                _owner.Post(_ =>
                {
                    Volatile.Write(ref _refreshPosted, 0);
                    RefreshSafely();
                }, null);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                Volatile.Write(ref _refreshPosted, 0);
                Lose(ex);
            }
        }

        // Nonthrowing refresh revokes an unshowable run.
        internal void RefreshSafely()
        {
            try
            {
                Refresh();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                Lose(ex);
            }
        }

        // Unshowable pauses are revoked so nobody can decide them blindly.
        private void Lose(Exception reason)
        {
            if (_controller.Breakpoints.Operator is BreakpointOperator run)
            {
                _controller.LoseBreakpointView(run.Generation, reason);
            }
            else
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"The breakpoints view could not be updated: {reason}");
            }
        }

        // Reconcile pending pauses while retaining existing row objects.
        private void Reconcile()
        {
            BreakpointOperator run = _settings.Operator;
            long generation = run?.Generation ?? 0;
            BreakpointOperatorView view = _settings.View;
            IReadOnlyList<BreakpointPause> pending =
                run == null || _settings.IsRevoked || view == null || view.Generation != generation
                    ? Array.Empty<BreakpointPause>()
                    : view.Pending;
            if (generation != _rowsGeneration)
            {
                _decided.Clear();
                _rowsGeneration = generation;
            }

            var pendingIds = new HashSet<Guid>(pending.Count);
            foreach (BreakpointPause pause in pending)
            {
                pendingIds.Add(pause.Id);
            }
            _decided.IntersectWith(pendingIds);
            var wanted = new List<BreakpointPause>(pending.Count);
            wanted.AddRange(pending.Where(pause => !_decided.Contains(pause.Id)));
            if (Shows(wanted))
            {
                return;
            }

            Reconciling?.Invoke();
            try
            {
                var keep = new HashSet<Guid>(wanted.Count);
                foreach (BreakpointPause pause in wanted)
                {
                    keep.Add(pause.Id);
                }
                for (int index = _rows.Count - 1; index >= 0; index--)
                {
                    if (!keep.Contains(_rows[index].PauseId) || _rows[index].Generation != generation)
                    {
                        _rows.RemoveAt(index);
                    }
                }
                for (int index = 0; index < wanted.Count; index++)
                {
                    BreakpointPause pause = wanted[index];
                    if (index < _rows.Count && _rows[index].PauseId == pause.Id)
                    {
                        continue;
                    }
                    int existing = IndexOf(pause.Id, index + 1);
                    if (existing >= 0)
                    {
                        _rows.Move(existing, index);
                    }
                    else
                    {
                        _rows.Insert(index, new BreakpointPauseRow(run, pause));
                    }
                }
            }
            finally
            {
                Reconciled?.Invoke();
            }
        }

        private bool Shows(List<BreakpointPause> pauses)
        {
            if (pauses.Count != _rows.Count)
            {
                return false;
            }
            for (int index = 0; index < pauses.Count; index++)
            {
                if (_rows[index].PauseId != pauses[index].Id)
                {
                    return false;
                }
            }
            return true;
        }

        private int IndexOf(Guid pauseId, int start)
        {
            for (int index = start; index < _rows.Count; index++)
            {
                if (_rows[index].PauseId == pauseId)
                {
                    return index;
                }
            }
            return -1;
        }

        // Start discards unapplied drafts; transitions that start nothing preserve them.
        private void KeepDraftCurrent()
        {
            BreakpointConfiguration committed = _settings.Configuration;
            bool replaced = !ReferenceEquals(committed, _committed);
            bool locked = _running || _settings.Operator != null;
            if (!replaced && !locked)
            {
                return;
            }
            bool dirty = _committed != null && DiffersFrom(_committed);
            if (!replaced && !dirty)
            {
                return;
            }
            _committed = committed;
            SetDraft(committed);
            if (dirty && !_applying)
            {
                _notice = Text(replaced ? "BREAKPOINTS_NOTICE_DRAFT_REPLACED" : "BREAKPOINTS_NOTICE_DRAFT_DISCARDED");
                Noticed?.Invoke();
            }
        }

        private bool DiffersFrom(BreakpointConfiguration configuration)
        {
            string pattern = _draftUrl.Trim();
            BreakpointTarget target = configuration.Target;
            BreakpointPlan plan = configuration.Plan;

            bool stageCounts = target != null || (!_draftPlan && pattern.Length > 0);
            return _draftLocalTest != configuration.LocalTestCapture ||
                _draftPause != configuration.PauseEnabled ||
                _draftPlan != (plan != null) ||
                !string.Equals(
                    pattern,
                    plan?.Matcher.Pattern ?? target?.Url ?? string.Empty,
                    StringComparison.Ordinal) ||
                (stageCounts && _draftStageIndex != StageIndex(target?.Stage ?? BreakpointStage.Request)) ||
                plan != null && PlanDiffers(plan);
        }

        private void SetDraft(BreakpointConfiguration configuration)
        {
            _draftLocalTest = configuration.LocalTestCapture;
            _draftPause = configuration.PauseEnabled;
            BreakpointPlan plan = configuration.Plan;
            _draftPlan = plan != null;
            _draftStageIndex = plan == null
                ? StageIndex(configuration.Target?.Stage ?? BreakpointStage.Request)
                : PlanStageIndex(plan.Stages);
            _draftUrl = plan?.Matcher.Pattern ?? configuration.Target?.Url ?? string.Empty;
            _draftMatchModeIndex = MatchModeIndex(plan?.Matcher.Mode ?? HttpRequestMatchMode.Glob);
            _draftComparisonIndex = ComparisonIndex(plan?.Matcher.Comparison ?? HttpRequestMatchComparison.Native);
            _draftMethod = plan?.Matcher.Method ?? "GET";
            _draftRequestStage = plan?.Has(BreakpointCheckpointFlags.Request) ?? true;
            _draftMockStage = plan?.Has(BreakpointCheckpointFlags.MockResponse) ?? false;
            _draftForwardedStage = plan?.Has(BreakpointCheckpointFlags.ForwardedResponse) ?? false;
            _draftStatusCodes = plan?.StatusCodes == null ? string.Empty : string.Join(",", plan.StatusCodes.Order());
            _draftScopeIndex = ScopeIndex(plan?.Scope ?? BreakpointTargetScope.LoopbackOnly);
        }

        private bool PlanDiffers(BreakpointPlan plan)
        {
            IReadOnlySet<int> statuses;
            try
            {
                statuses = ParseStatusCodes(_draftStatusCodes);
            }
            catch (ArgumentException)
            {
                return true;
            }
            return MatchModeAt(_draftMatchModeIndex) != plan.Matcher.Mode ||
                ComparisonAt(_draftComparisonIndex) != plan.Matcher.Comparison ||
                !string.Equals(_draftMethod.Trim(), plan.Matcher.Method, StringComparison.Ordinal) ||
                DraftStages != plan.Stages ||
                ScopeAt(_draftScopeIndex) != plan.Scope ||
                !SetEquals(statuses, plan.StatusCodes);
        }

        private static IReadOnlySet<int> ParseStatusCodes(string text)
        {
            string value = text?.Trim() ?? string.Empty;
            if (value.Length == 0)
            {
                return null;
            }
            var statuses = new HashSet<int>();
            foreach (string part in value.Split(
                [',', ' ', '\t', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int status))
                {
                    throw new ArgumentException("The response status filter is invalid.", nameof(text));
                }
                statuses.Add(status);
            }
            return statuses;
        }

        private static bool SetEquals(IReadOnlySet<int> left, IReadOnlySet<int> right) =>
            left == null ? right == null : right != null && left.SetEquals(right);

        private bool GatewayScopeRequired(BreakpointConfiguration configuration) =>
            _controller.GatewayRequiresAuthorizedBreakpointPlan(configuration);

        private static string StagesText(BreakpointCheckpointFlags stages)
        {
            var names = new List<string>(3);
            if ((stages & BreakpointCheckpointFlags.Request) != 0)
            {
                names.Add(Text("BREAKPOINTS_STAGE_REQUEST"));
            }
            if ((stages & BreakpointCheckpointFlags.MockResponse) != 0)
            {
                names.Add(Text("BREAKPOINTS_STAGE_MOCK"));
            }
            if ((stages & BreakpointCheckpointFlags.ForwardedResponse) != 0)
            {
                names.Add(Text("BREAKPOINTS_STAGE_ORIGIN"));
            }
            return string.Join(", ", names);
        }

        private static string ScopeText(BreakpointTargetScope scope) =>
            Text(scope == BreakpointTargetScope.AnyHttpOrigin ? "BREAKPOINTS_SCOPE_ANY" : "BREAKPOINTS_SCOPE_LOOPBACK");

        private static int PlanStageIndex(BreakpointCheckpointFlags stages) =>
            stages == (BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.MockResponse)
                ? 3
                : stages == (BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse)
                    ? 4
                    : stages == (BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.MockResponse |
                        BreakpointCheckpointFlags.ForwardedResponse)
                        ? 5
                        : -1;

        private void SetDraftText(ref string field, string value)
        {
            string text = value ?? string.Empty;
            if (string.Equals(field, text, StringComparison.Ordinal))
            {
                return;
            }
            field = text;
            Publish();
        }

        private void SetDraftFlag(ref bool field, bool value)
        {
            if (field == value)
            {
                return;
            }
            field = value;
            if (_draftPlan)
            {
                _draftStageIndex = PlanStageIndex(DraftStages);
            }
            Publish();
        }

        private BreakpointCheckpointFlags DraftStages =>
            (_draftRequestStage ? BreakpointCheckpointFlags.Request : BreakpointCheckpointFlags.None) |
            (_draftMockStage ? BreakpointCheckpointFlags.MockResponse : BreakpointCheckpointFlags.None) |
            (_draftForwardedStage ? BreakpointCheckpointFlags.ForwardedResponse : BreakpointCheckpointFlags.None);

        private void Publish()
        {
            foreach ((string name, Func<BreakpointsPresenter, object> read) in s_published)
            {
                object value = read(this);
                if (_values.TryGetValue(name, out object old) && Equals(old, value))
                {
                    continue;
                }
                _values[name] = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }
    }

    internal enum BreakpointApplyOutcome
    {
        None,

        Applied,

        UrlRefused,

        PlanRefused,

        Failed,
    }

    // Desktop row for one pending pause.
    public sealed class BreakpointPauseRow : INotifyPropertyChanged
    {
        private string _timeLeftText;

        internal BreakpointPauseRow(BreakpointOperator run, BreakpointPause pause)
        {
            Operator = run ?? throw new ArgumentNullException(nameof(run));
            Pause = pause ?? throw new ArgumentNullException(nameof(pause));
            StageText = BreakpointsPresenter.StageName(pause.Stage);
            BodySizeText = ResponseCaptureNoticeConverter.FormatSize(pause.BodyBytes);
            Description = BreakpointsPresenter.Text(
                "BREAKPOINTS_ROW_NAME", pause.RequestNumber, pause.Method, StageText, BodySizeText);
            Tick();
        }

        public event PropertyChangedEventHandler PropertyChanged;

        internal BreakpointOperator Operator { get; }
        internal BreakpointPause Pause { get; }
        internal long Generation => Operator.Generation;
        internal Guid PauseId => Pause.Id;
        internal long Revision => Pause.Revision;
        internal BreakpointStage Stage => Pause.Stage;
        internal CaptureRowKey Row => Pause.Row;

        public int RequestNumber => Pause.RequestNumber;
        public string Method => Pause.Method;
        public string StageText { get; }
        public string BodySizeText { get; }
        public string TimeLeftText => _timeLeftText;

        // The row's name for assistive technology. It leaves out the time left, which changes every second.
        public string Description { get; }

        // Seconds left, rounded up, so that a pause reads 0 only once it has expired.
        internal void Tick()
        {
            long seconds = (long)Math.Ceiling(Operator.Remaining(Pause).TotalSeconds);
            string text = BreakpointsPresenter.Text("BREAKPOINTS_SECONDS_LEFT", seconds);
            if (string.Equals(text, _timeLeftText, StringComparison.Ordinal))
            {
                return;
            }
            _timeLeftText = text;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeLeftText)));
        }

        public override string ToString() => Description;
    }
}
