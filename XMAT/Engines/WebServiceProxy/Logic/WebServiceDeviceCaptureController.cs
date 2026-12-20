// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.Scripting;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XboxClient.XboxClientConnection;

namespace XMAT.WebServiceCapture
{
    public partial class WebServiceDeviceCaptureController : INotifyPropertyChanged, IDeviceCaptureController
    {
        private enum CaptureDataSource
        {
            ActiveTable,
            LoadedDataset
        }

        private enum ScriptPolicyResult
        {
            Completed,
            FailedOpen,
            Aborted
        }

        class ControllerParameters : ICaptureMethodParameters
        {
            private readonly WebServiceDeviceCaptureController _owner;
            private bool _gatewaySettingsMalformed;
            public UInt16 Port { get; internal set; }
            public UInt16 PendingPort { get; internal set; }
            public string ProxyHost { get; internal set; }
            public string GatewayMode { get; internal set; }
            public string GatewayEndpoint { get; internal set; }
            public string GatewayAuthentication { get; internal set; }
            public Guid? GatewayCredentialId { get; internal set; }
            public int? GatewayConnectTimeoutSeconds { get; internal set; }
            internal bool GetGatewaySettingsMalformed() => _gatewaySettingsMalformed;

            internal void SetGatewaySettingsMalformed(bool value) => _gatewaySettingsMalformed = value;

            internal ControllerParameters(WebServiceDeviceCaptureController owner)
            {
                _owner = owner;
                Port = 0;
                SetGatewayConfiguration(CaptureGatewayConfiguration.Direct);
            }

            public void Serialized() { }
            public void DeserializeFrom(JsonElement serializedObject)
            {
                if (_owner._initialized || _owner._portReservation != null ||
                    _owner._pendingPortReservation != null || _owner.IsRunning || _owner.IsTransitioning)
                {
                    throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_USE_CHANGE"));
                }
                JsonElement prop;

                if (serializedObject.TryGetProperty(nameof(Port), out prop))
                {
                    Port = prop.GetUInt16();
                }
                if (serializedObject.TryGetProperty(nameof(PendingPort), out prop))
                {
                    PendingPort = prop.GetUInt16();
                }
                if (serializedObject.TryGetProperty(nameof(ProxyHost), out prop))
                {
                    ProxyHost = prop.GetString();
                }
                bool hasGatewayMode = serializedObject.TryGetProperty(nameof(GatewayMode), out prop);
                GatewayMode = hasGatewayMode
                    ? ReadString(prop, nameof(GatewayMode))
                    : nameof(CaptureGatewayMode.Direct);
                bool hasEndpoint = serializedObject.TryGetProperty(nameof(GatewayEndpoint), out prop);
                GatewayEndpoint = hasEndpoint ? ReadString(prop, nameof(GatewayEndpoint), allowNull: true) : null;
                bool hasAuthentication = serializedObject.TryGetProperty(nameof(GatewayAuthentication), out prop);
                GatewayAuthentication = hasAuthentication
                    ? ReadString(prop, nameof(GatewayAuthentication), allowNull: true)
                    : null;
                bool hasCredential = serializedObject.TryGetProperty(nameof(GatewayCredentialId), out prop);
                GatewayCredentialId = hasCredential ? ReadGuid(prop) : null;
                bool hasTimeout = serializedObject.TryGetProperty(nameof(GatewayConnectTimeoutSeconds), out prop);
                GatewayConnectTimeoutSeconds = hasTimeout ? ReadInt32(prop) : null;
                if (!hasGatewayMode && (hasEndpoint || hasAuthentication || hasCredential || hasTimeout))
                {
                    _gatewaySettingsMalformed = true;
                }
            }

            internal bool TryGetGatewayConfiguration(
                out CaptureGatewayConfiguration configuration,
                out GatewayConfigurationFailure failure)
            {
                configuration = null;
                if (_gatewaySettingsMalformed)
                {
                    failure = GatewayConfigurationFailure.InvalidMode;
                    return false;
                }
                if (string.Equals(GatewayMode, nameof(CaptureGatewayMode.Direct), StringComparison.Ordinal))
                {
                    if (GatewayEndpoint != null || GatewayAuthentication != null || GatewayCredentialId.HasValue ||
                        GatewayConnectTimeoutSeconds.HasValue)
                    {
                        failure = GatewayConfigurationFailure.InvalidMode;
                        return false;
                    }
                    configuration = CaptureGatewayConfiguration.Direct;
                    failure = GatewayConfigurationFailure.None;
                    return true;
                }

                if (!string.Equals(GatewayMode, nameof(CaptureGatewayMode.Upstream), StringComparison.Ordinal))
                {
                    failure = GatewayConfigurationFailure.InvalidMode;
                    return false;
                }
                if (!Enum.TryParse(
                        GatewayAuthentication,
                        ignoreCase: false,
                        out GatewayAuthenticationKind authentication))
                {
                    failure = GatewayConfigurationFailure.InvalidAuthentication;
                    return false;
                }
                if (!UpstreamGatewayConfiguration.TryCreate(
                        GatewayEndpoint,
                        authentication,
                        GatewayCredentialId,
                        GatewayConnectTimeoutSeconds ?? UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds,
                        out UpstreamGatewayConfiguration upstream,
                        out failure))
                {
                    return false;
                }
                configuration = upstream;
                return true;
            }

            internal void SetGatewayConfiguration(CaptureGatewayConfiguration configuration)
            {
                ArgumentNullException.ThrowIfNull(configuration);
                _gatewaySettingsMalformed = false;
                GatewayMode = configuration.Mode.ToString();
                if (configuration is UpstreamGatewayConfiguration upstream)
                {
                    GatewayEndpoint = upstream.Endpoint.Display;
                    GatewayAuthentication = upstream.Authentication.ToString();
                    GatewayCredentialId = upstream.CredentialId;
                    GatewayConnectTimeoutSeconds = upstream.ConnectTimeoutSeconds;
                }
                else
                {
                    GatewayEndpoint = null;
                    GatewayAuthentication = null;
                    GatewayCredentialId = null;
                    GatewayConnectTimeoutSeconds = null;
                }
            }

            private string ReadString(JsonElement value, string property, bool allowNull = false)
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
                if (allowNull && value.ValueKind == JsonValueKind.Null)
                {
                    return null;
                }
                _gatewaySettingsMalformed = true;
                return "\0" + property;
            }

            private Guid? ReadGuid(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Null)
                {
                    return null;
                }
                if (value.ValueKind == JsonValueKind.String && value.TryGetGuid(out Guid id))
                {
                    return id;
                }
                _gatewaySettingsMalformed = true;
                return Guid.Empty;
            }

            private int? ReadInt32(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Null)
                {
                    return null;
                }
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
                {
                    return number;
                }
                _gatewaySettingsMalformed = true;
                return 0;
            }
        }

        public bool IsRunning
        {
            get => _isRunning;
            set
            {
                if (_isRunning == value)
                {
                    return;
                }

                _isRunning = value;
                RaisePropertyChange();
                RaisePropertyChange(nameof(CaptureStatusText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
        public bool IsTransitioning
        {
            get => _isTransitioning;
            internal set
            {
                if (_isTransitioning == value)
                {
                    return;
                }

                _isTransitioning = value;
                RaisePropertyChange();
                CommandManager.InvalidateRequerySuggested();
            }
        }
        public UInt16 Port
        {
            get => _parameters.Port;
            set
            {
                if (_initialized || _portReservation != null || IsRunning || IsTransitioning)
                {
                    throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_USE_CHANGE"));
                }
                _parameters.Port = value;
                RaisePropertyChange();
                RaisePropertyChange(nameof(PortDescription));
            }
        }
        public UInt16 PendingPort => _parameters.PendingPort;
        internal string ProxyHost => _parameters.ProxyHost;
        internal CaptureGatewayConfiguration GatewayConfiguration =>
            _parameters.TryGetGatewayConfiguration(out CaptureGatewayConfiguration configuration, out _)
                ? configuration
                : null;
        internal GatewayConfigurationFailure GatewayConfigurationError =>
            _parameters.TryGetGatewayConfiguration(out _, out GatewayConfigurationFailure failure)
                ? GatewayConfigurationFailure.None
                : failure;
        internal bool UsesUpstreamGateway => GatewayConfiguration?.Mode == CaptureGatewayMode.Upstream;
        public bool ShowsGatewayStatus => GatewayConfiguration is not DirectGatewayConfiguration;
        public string GatewayStatusText => GatewayConfiguration switch
        {
            UpstreamGatewayConfiguration upstream =>
                Localization.GetLocalizedString(
                    "GATEWAY_STATUS_UPSTREAM",
                    upstream.Endpoint.Display.Length <= 80
                        ? upstream.Endpoint.Display
                        : string.Concat(upstream.Endpoint.Display.AsSpan(0, 79), "…")),
            DirectGatewayConfiguration =>
                Localization.GetLocalizedString("GATEWAY_STATUS_DIRECT"),
            _ => Localization.GetLocalizedString("GATEWAY_STATUS_INVALID"),
        };
        internal bool HasPortReservation => _portReservation != null;
        internal bool HasPendingPortReservation => _pendingPortReservation != null;
        public bool HasPendingPort => PendingPort != 0;
        public string PortStatus { get => _portStatus; private set { _portStatus = value; RaisePropertyChange(); } }
        public string ImportNotice { get; private set; }
        public string CaptureStatusText => Localization.GetLocalizedString(
            _readOnly ? "PROXY_CAPTURE_READ_ONLY" : IsRunning ? "PROXY_CAPTURE_RUNNING" : "PROXY_CAPTURE_STOPPED");
        public string PortDescription => Localization.GetLocalizedString(
            _readOnly ? "PROXY_PORT_NONE" : IsPortValid ? "PROXY_PORT_DESCRIPTION" : "PROXY_PORT_UNASSIGNED", Port);
        public bool IsPortChangeInProgress => _portChangeCancellation != null;
        public bool IsPortValid { get => Port > 0; }
        internal bool CanBeginTransition => !IsRunning && !IsTransitioning;
        internal bool CanBeginStopTransition => IsRunning && !IsTransitioning;

        // NOTE: this is an 'object' because the parameters are
        // serialized/deserialized and the Json serializer
        // relies on this type to handle the reflection of derived
        // classes properly as per this document:
        // https://docs.microsoft.com/en-us/dotnet/standard/serialization/system-text-json-polymorphism
        public /*CaptureMethodParameters*/object Parameters { get => _parameters; }

        public ProxyConnectionsCollection ProxyConnections { get; internal set; }
        public ICaptureMethod CaptureMethod { get; internal set; }
        public ObservableCollection<CheckedListItem> StatusFilterList { get; set; }
        public ObservableCollection<CheckedListItem> HostFilterList { get; set; }
        public ObservableCollection<CheckedListItem> MethodFilterList { get; set; }
        public WebSocketMessagesCollection WebSocketMessages { get; private set; }
        public string DeviceName { get; }
        public NetworkShapingController Shaping { get; } = new();
        public int BodyTimeoutSeconds { get; private set; } = 120;
        private NetworkShapingMetadata _importedShaping;
        // Completed live traces, each kept with the body deadline that was in force while it was captured.
        private NetworkShapingMetadata _retainedShaping;
        internal event EventHandler ShapingMetadataChanged;
        internal NetworkShapingMetadata ImportedShaping
        {
            get => _importedShaping;
            set
            {
                if (ReferenceEquals(_importedShaping, value))
                {
                    return;
                }
                _importedShaping = value;
                try
                {
                    ShapingMetadataChanged?.Invoke(this, EventArgs.Empty);
                }
                finally
                {
                    NotifyPropertyChangesSafely(nameof(ShapingStatusText));
                }
            }
        }
        internal NetworkShapingMetadata RecordedShaping =>
            NetworkShapingMetadata.Combine(new[]
            {
                ImportedShaping,
                _retainedShaping,
                _readOnly ? null : NetworkShapingMetadata.From(Shaping, BodyTimeoutSeconds),
            });
        public string ShapingStatusText => _readOnly ||
            (Shaping.Current.Mode == NetworkShapingMode.Off && RecordedShaping != null)
            ? Localization.GetLocalizedString(RecordedShaping == null ? "SHAPING_OFF" : "SHAPING_RECORDED")
            : Shaping.Current.Mode == NetworkShapingMode.Shape
                ? Localization.GetLocalizedString(
                    "SHAPING_ACTIVE", Shaping.Current.DownKbps, Shaping.Current.UpKbps,
                    Shaping.Current.LatencyMs, Shaping.Current.JitterMs)
                : Localization.GetLocalizedString("SHAPING_" + Shaping.Current.Mode.ToString().ToUpperInvariant());

        internal async Task<Operations.OperationResult<NetworkShapingProfile>> ConfigureShapingAsync(
            NetworkShapingProfile profile,
            int bodyTimeoutSeconds)
        {
            if (_readOnly || IsTransitioning || (IsRunning && BodyTimeoutSeconds != bodyTimeoutSeconds))
            {
                return Operations.OperationResult<NetworkShapingProfile>.Failure(
                    Operations.OperationOutcome.InvalidInput,
                    new Operations.OperationDiagnostic(
                        "capture.shaping.running-timeout",
                        Operations.OperationDiagnosticSeverity.Error,
                        "A running capture cannot change its body deadline; stop the capture first."));
            }
            int previous = BodyTimeoutSeconds;
            // Invalid settings fall through to the operation, which rejects them without touching history.
            if (IsValidShaping(profile, bodyTimeoutSeconds))
            {
                bool newTrace = bodyTimeoutSeconds != previous;
                NetworkShapingMetadata retained = newTrace
                    ? NetworkShapingMetadata.Combine(new[]
                    {
                        _retainedShaping,
                        NetworkShapingMetadata.From(Shaping, previous),
                    })
                    : _retainedShaping;
                if (!CanRecordShaping(profile, retained, newTrace))
                {
                    return Operations.OperationResult<NetworkShapingProfile>.Failure(
                        Operations.OperationOutcome.Conflict,
                        new Operations.OperationDiagnostic(
                            SetNetworkShapingOperation.HistoryFullCode,
                            Operations.OperationDiagnosticSeverity.Error,
                            SetNetworkShapingOperation.HistoryFullMessage));
                }
                if (newTrace)
                {
                    // Completed traffic keeps the deadline it was captured under.
                    _retainedShaping = retained;
                    ResetShapingHistory();
                }
            }
            BodyTimeoutSeconds = bodyTimeoutSeconds;
            var result = await new SetNetworkShapingOperation().ExecuteAsync(
                new SetNetworkShapingRequest(Shaping, profile, bodyTimeoutSeconds),
                Operations.OperationContext.None,
                CancellationToken.None);
            if (!result.Succeeded)
            {
                BodyTimeoutSeconds = previous;
            }
            RaisePropertyChange(nameof(ShapingStatusText));
            return result;
        }

        private static bool IsValidShaping(NetworkShapingProfile profile, int bodyTimeoutSeconds)
        {
            try
            {
                new NetworkShapingPlan(1, profile, BodyTimeoutSeconds: bodyTimeoutSeconds).Validate();
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        // Keeps the saved metadata within its trace and change limits. Like the live controller, entries
        // are reserved so that Disconnect and then Off can always be recorded.
        private bool CanRecordShaping(NetworkShapingProfile profile, NetworkShapingMetadata retained, bool newTrace)
        {
            NetworkShapingTrace[] kept = new[] { ImportedShaping, retained }
                .Where(metadata => metadata != null)
                .SelectMany(metadata => metadata.Traces)
                .ToArray();
            int reserve = profile.Mode switch
            {
                NetworkShapingMode.Off => 0,
                NetworkShapingMode.Disconnect => 1,
                _ => 2,
            };
            int liveChanges = newTrace ? 2 : Shaping.History.Count + 1;
            return HasRoomForLiveTrace(kept, liveChanges + reserve);
        }

        private static bool HasRoomForLiveTrace(IReadOnlyCollection<NetworkShapingTrace> kept, int liveChanges) =>
            kept.Count < NetworkShapingMetadata.MaximumTraces &&
            kept.Sum(trace => trace.Changes.Count) + liveChanges <= NetworkShapingMetadata.MaximumChanges;

        // Call before replacing any rows. A writable tab keeps recording after an import, so the imported
        // history must leave room for the live trace (restarted at the current condition) plus Disconnect
        // and then Off. A read-only tab records nothing live.
        internal void EnsureRoomForImportedShaping(NetworkShapingMetadata imported)
        {
            if (!_readOnly && imported != null && !HasRoomForLiveTrace(imported.Traces, 3))
            {
                throw new System.IO.InvalidDataException(Localization.GetLocalizedString("WEBCAP_IMPORT_SHAPING_FULL"));
            }
        }

        // Replacing the captured rows replaces their shaping history too. The current condition stays active.
        internal void ReplaceShapingHistory(NetworkShapingMetadata imported)
        {
            _retainedShaping = null;
            if (_readOnly)
            {
                // A read-only tab records no live history; only its imported history changes.
                ImportedShaping = imported;
                return;
            }
            _importedShaping = imported;
            ResetShapingHistory();
        }

        private void ResetShapingHistory()
        {
            if (!Shaping.ResetHistory())
            {
                PublicUtilities.AppLog(LogLevel.ERROR, "Reset the capture's shaping history, but its notification failed.");
            }
        }

        internal bool CanDeleteSessions =>
            !_readOnly &&
            _captureDataSource == CaptureDataSource.ActiveTable &&
            _dataTable is IExactCaptureRowDelete;
        internal CaptureSourceStamp SourceStamp => new(_sourceId, Interlocked.Read(ref _retirementEpoch));
        public ProcessFilterSpec ProcessFilter { get; private set; }
        internal ClientProcessResolver ProcessResolverOverride { get; set; }
        internal TimeSpan? CaptureCallbackDrainTimeoutOverride { get; set; }

        // Also receives the warnings and script timeouts that this controller writes to the application log.
        internal Action<LogLevel, string> LogObserver { get; set; }

        internal CaptureDeleteResult DeleteSessions(
            IReadOnlyList<CaptureDeleteTarget> targets,
            IReadOnlySet<CaptureRowKey> currentlyVisible)
        {
            ArgumentNullException.ThrowIfNull(targets);
            ArgumentNullException.ThrowIfNull(currentlyVisible);
            if (!CanDeleteSessions)
            {
                throw new InvalidOperationException("This capture cannot delete sessions.");
            }

            var candidates = new List<DeleteCandidate>(targets.Count);
            var committedIds = new HashSet<long>();
            var deleted = new List<CaptureRowKey>(targets.Count);
            var deletedSet = new HashSet<CaptureRowKey>();
            int retainedHidden = 0;
            int unavailable = 0;
            CaptureSourceStamp stamp;
            using (_captureRows.EnterMutation())
            {
                foreach (CaptureDeleteTarget target in targets)
                {
                    if (target == null)
                    {
                        unavailable++;
                        continue;
                    }
                    if (!currentlyVisible.Contains(target.Key))
                    {
                        retainedHidden++;
                        continue;
                    }
                    if (target.Model == null ||
                        !target.Model.TryGetTarget(out ProxyConnectionModel model) ||
                        model.RecordRowId != target.Key.RowId ||
                        !ReferenceEquals(ProxyConnections.ByKey(target.Key), model) ||
                        _captureRows.Lookup(target.Key) != CaptureRowLookup.Current)
                    {
                        unavailable++;
                        continue;
                    }
                    candidates.Add(new DeleteCandidate(target.Key, model.RecordRowId));
                }

                _captureRows.PrepareRetirement(candidates.Count);
                committedIds.EnsureCapacity(candidates.Count);
                deletedSet.EnsureCapacity(candidates.Count);
                IReadOnlyList<long> committed = ((IExactCaptureRowDelete)_dataTable).DeleteRows(
                    DeviceName,
                    candidates.Select(candidate => candidate.RowId).ToArray());
                if (committed.Count != 0)
                {
                    AdvanceSourceStamp();
                }
                committedIds.UnionWith(committed);
                foreach (DeleteCandidate candidate in candidates)
                {
                    if (committedIds.Contains(candidate.RowId) &&
                        deletedSet.Add(candidate.Key))
                    {
                        deleted.Add(candidate.Key);
                    }
                    else
                    {
                        unavailable++;
                    }
                }
                _captureRows.Retire(deleted);
                stamp = SourceStamp;
            }

            if (deleted.Count != 0)
            {
                if (SelectedConnectionModel != null &&
                    deletedSet.Contains(SelectedConnectionModel.RowKey))
                {
                    SelectedConnectionModel = null;
                }
                if (SelectedWebSocketMessage != null &&
                    deletedSet.Contains(SelectedWebSocketMessage.RowKey))
                {
                    SelectedWebSocketMessage = null;
                }
                try
                {
                    ProxyConnections.RemoveByRowKeys(deletedSet);
                }
                finally
                {
                    WebSocketMessages.RemoveByRowKeys(deletedSet);
                }
            }
            return new CaptureDeleteResult(
                targets.Count,
                deleted.AsReadOnly(),
                retainedHidden,
                unavailable,
                stamp);
        }
        public ProxyConnectionModel SelectedConnectionModel
        {
            get => _selectedConnectionModel;
            set
            {
                _selectedConnectionModel = value;
                RaisePropertyChange();
            }
        }

        public ScriptCollection Scripts { get; set; }
        public ScriptTypeCollection ScriptTypes { get; set; }
        // The application's session host lists; stable for the controller's lifetime.
        public HostListPolicy HostListPolicy { get; }
        public BlockListModel BlockList => HostListPolicy.BlockList;

        public AutoResponderRules AutoResponder { get; } = new();
        public BypassListModel BypassList => HostListPolicy.BypassList;
        public WebSocketMessageModel SelectedWebSocketMessage
        {
            get => _selectedWebSocketMessage;
            set
            {
                _selectedWebSocketMessage = value;
                RaisePropertyChange();
            }
        }

        internal void SetImportNotice(string notice)
        {
            if (ImportNotice == notice)
            {
                return;
            }

            ImportNotice = notice;
            RaisePropertyChange(nameof(ImportNotice));
        }

        internal void SetProcessFilter(ProcessFilterSpec spec)
        {
            ProcessFilterSpec normalized = XMAT.Operations.Processes.ProcessFilter.Compile(spec).Specification;
            if (ProcessFilter.Include.SequenceEqual(normalized.Include, StringComparer.Ordinal) &&
                ProcessFilter.Exclude.SequenceEqual(normalized.Exclude, StringComparer.Ordinal))
            {
                return;
            }
            ProcessFilter = normalized;
            RaisePropertyChange(nameof(ProcessFilter));
        }

        internal IReadOnlyList<CaptureSessionRef> SnapshotProcessSessions(string ordinalDeviceId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ordinalDeviceId);
            return ProxyConnections
                .Select(model => new CaptureSessionRef(
                    EnsureRowKey(model),
                    ordinalDeviceId,
                    model.ClientProcess))
                .ToList();
        }

        internal ICaptureExportSnapshot CreateExportSnapshot(string ordinalDeviceId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ordinalDeviceId);
            bool ownsDataset = _captureDataSource == CaptureDataSource.ActiveTable;
            IDataset dataset = _captureDataSource == CaptureDataSource.LoadedDataset
                ? _loadedCaptureDataset
                : _dataTable?.Dataset;
            if (dataset == null)
            {
                throw new InvalidOperationException("The capture has no data source.");
            }
            try
            {
                return CreateExportSnapshotCore(ordinalDeviceId, dataset, ownsDataset);
            }
            catch
            {
                if (ownsDataset)
                {
                    (dataset as IDisposable)?.Dispose();
                }
                throw;
            }
        }

        private ICaptureExportSnapshot CreateExportSnapshotCore(
            string ordinalDeviceId,
            IDataset dataset,
            bool ownsDataset)
        {
            IReadOnlyList<SqLtSchemaColumn> captureFields =
                ((IRawCaptureDataset)dataset).Columns;
            ImportedCaptureSource? importedSource =
                LoadedCaptureDatabaseRegistry.ImportedSourceFor(this);
            SqLtFileIdentity? inputIdentity = importedSource?.Identity ??
                LoadedCaptureDatabaseRegistry.DatabaseFor(this)?.Identity;
            string inputPath = importedSource?.SourcePath;
            IVersionedCaptureTable versioned = _captureDataSource == CaptureDataSource.ActiveTable
                ? _dataTable as IVersionedCaptureTable
                : null;
            var frozen = new Dictionary<CaptureRowKey, FrozenExportRow>();
            var sessions = new List<CaptureExportSession>();
            IDataset freezeDataset = ownsDataset && _dataTable is { } table
                ? table.Subset(
                    WebServiceCaptureMethod.FieldKey_DeviceName,
                    WebServiceCaptureMethod.FieldKey_ResponseTimestamp,
                    WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders)
                : null;
            using (freezeDataset as IDisposable)
            {
                using (_captureRows.EnterMutation())
                using (versioned?.EnterRead())
                {
                    Dictionary<long, IDataRecord> records = freezeDataset == null
                        ? null
                        : freezeDataset.DataRecordsWhen(
                            new FieldValue<string>(
                                WebServiceCaptureMethod.FieldKey_DeviceName,
                                DeviceName))
                        .ToDictionary(record => (long)record.RowId);
                    foreach (ProxyConnectionModel model in ProxyConnections)
                    {
                        CaptureRowKey key = EnsureRowKey(model);
                        IDataRecord record = null;
                        if (records != null &&
                            !records.TryGetValue(model.RecordRowId, out record))
                        {
                            continue;
                        }
                        long version = versioned?.VersionOf(model.RecordRowId) ?? 0;
                        ClientProcessInfo process = model.ClientProcess;
                        bool responseHeaders = records == null
                            ? !string.IsNullOrEmpty(model.ResponseLineAndHeaders)
                            : !string.IsNullOrEmpty(
                                record.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders));
                        bool responseTimestamp = records == null
                            ? model.HasRecordedResponseTimestamp
                            : !string.IsNullOrEmpty(
                                record.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp));
                        var harReference = new HarCaptureReader.MetadataReference(model.HarMetadata);
                        var session = new CaptureExportSession(
                            key,
                            ordinalDeviceId,
                            model.Host ?? string.Empty,
                            model.Path ?? string.Empty,
                            model.Status ?? string.Empty,
                            model.Method ?? string.Empty,
                            process,
                            responseHeaders,
                            responseTimestamp,
                            version,
                            model.HeaderProvenance,
                            HarMetadata: harReference);
                        sessions.Add(session);
                        frozen.Add(
                            key,
                            new FrozenExportRow(model.RecordRowId, version, process, model, harReference));
                    }
                }
            }

            IReadOnlyList<SqLtSchemaColumn> deviceFields =
                CaptureExportSnapshot.StandardDeviceFields;
            IReadOnlyDictionary<string, RawExportRow> devices = new Dictionary<string, RawExportRow>
            {
                [ordinalDeviceId] = new RawExportRow(
                    default,
                    1,
                    0,
                    new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["DeviceType"] = (long)_deviceType,
                        [NetworkShapingMetadata.DeviceField] = NetworkShapingMetadata.Serialize(RecordedShaping),
                        ["DeviceName"] = DeviceName,
                        ["CaptureType"] = (long)CaptureType.WebProxy,
                    }),
            };

            CaptureExportChunk ReadRows(
                IReadOnlyList<CaptureRowKey> keys,
                CancellationToken cancellationToken)
            {
                var consumed = new List<CaptureRowKey>();
                var result = new List<RawExportRow>();
                var index = 0;
                long batchBytes = 0;
                using (_captureRows.EnterMutation())
                using (versioned?.EnterRead())
                {
                    while (index < keys.Count && result.Count < 64)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CaptureRowKey key = keys[index];
                        if (!frozen.TryGetValue(key, out FrozenExportRow expected) ||
                            !ReferenceEquals(ProxyConnections.ByKey(key), expected.Model))
                        {
                            consumed.Add(key);
                            index++;
                            continue;
                        }
                        IDataRecord record = dataset.DataRecordsFrom(expected.RowId, 1)
                            .FirstOrDefault(candidate => candidate.RowId == expected.RowId);
                        if (record == null)
                        {
                            consumed.Add(key);
                            index++;
                            continue;
                        }
                        if (versioned != null && versioned.VersionOf(expected.RowId) != expected.PayloadVersion)
                        {
                            throw new InvalidOperationException("The capture row changed after the export snapshot.");
                        }
                        Dictionary<string, object> values = CaptureRawValues.Read(record, captureFields);
                        CaptureRawValues.OverlayProcess(values, expected.Process);
                        long rowBytes = CaptureRawValues.Measure(values);
                        if (result.Count != 0 && batchBytes + rowBytes > 8 * 1024 * 1024)
                        {
                            break;
                        }
                        consumed.Add(key);
                        result.Add(new RawExportRow(
                            key,
                            expected.RowId,
                            expected.PayloadVersion,
                            values,
                            expected.HarMetadata));
                        batchBytes += rowBytes;
                        index++;
                        if (rowBytes > 8 * 1024 * 1024)
                        {
                            break;
                        }
                    }
                }
                return new CaptureExportChunk(consumed.ToArray(), result);
            }

            return new CaptureExportSnapshot(
                captureFields,
                deviceFields,
                devices,
                sessions.AsReadOnly(),
                IsRunning,
                "records",
                inputIdentity,
                null,
                ReadRows,
                destination => CaptureExportSnapshot.RejectSourceDestination(
                    destination,
                    inputPath,
                    inputIdentity),
                () =>
                {
                    if (ownsDataset)
                    {
                        (dataset as IDisposable)?.Dispose();
                    }
                },
                global::XMAT.DataAbstractionLayer.CaptureTextSource.Of(dataset));
        }

        private CaptureRowKey EnsureRowKey(ProxyConnectionModel model)
        {
            if (model.RowKey.SourceId == Guid.Empty)
            {
                ProxyConnections.AssignRowKey(
                    model,
                    new CaptureRowKey(
                        _sourceId,
                        -1,
                        model.RecordRowId,
                        checked(++_loadedIncarnation)));
            }
            return model.RowKey;
        }

        private sealed record FrozenExportRow(
            long RowId,
            long PayloadVersion,
            ClientProcessInfo Process,
            ProxyConnectionModel Model,
            HarCaptureReader.MetadataReference HarMetadata);

        private readonly record struct DeleteCandidate(CaptureRowKey Key, long RowId);

        private const int LoadedCapturesPageBreakSize = 100;
        private const int UiUpdateBatchSize = 50;
        private static readonly TimeSpan CaptureCallbackDrainTimeout =
            TimeSpan.FromSeconds(10);
        private static readonly TimeSpan DefaultScriptExecutionDeadline =
            TimeSpan.FromSeconds(60);
        // A failure probe must not hold a transition indefinitely; late results are ignored.
        private static readonly TimeSpan DefaultEnableFailureProbeTimeout =
            TimeSpan.FromSeconds(3);
        private static readonly TimeSpan ProgressUpdateInterval =
            TimeSpan.FromMilliseconds(100);

        private ProxyConnectionModel _selectedConnectionModel;
        private WebSocketMessageModel _selectedWebSocketMessage;
        private readonly DeviceType _deviceType;
        private readonly bool _readOnly;
        private readonly TimeSpan _scriptExecutionDeadline;
        private readonly TimeSpan _enableFailureProbeTimeout;
        private readonly Func<IEnumerable<IPAddress>> _getClassifierIp4Addresses;
        private IWebServiceProxy _webProxy;
        private IDataTable _dataTable;
        private IDataset _loadedCaptureDataset;
        private CaptureDataSource _captureDataSource = CaptureDataSource.ActiveTable;
        private readonly object _lockObj = new object();
        private readonly AsyncOperationTracker _captureCallbacks = new();
        private readonly object _managedReplayRouteGate = new();
        private ManagedReplayRouteState _managedReplayRoute;
        // The body array that each response's row holds, so an unchanged streamed prefix is stored once.
        private readonly ConditionalWeakTable<ServerResponse, byte[]> _storedResponseBodies = new();
        private readonly BatchedDispatcherQueue _uiUpdateQueue;
        private readonly Guid _sourceId = Guid.NewGuid();
        private readonly CaptureRowRegistry _captureRows;
        private CancellationTokenSource _captureCallbackCancellationTokenSource;
        // A start failed while its proxy was still stopping, so the capture callbacks, the UI queue and their
        // cancellation stay open until a stop finds the proxy stopped.
        private bool _failedStartCleanupPending;
        private Guid _activeRun;
        private long _retirementEpoch;
        private long _loadedIncarnation;
        private bool _isTransitioning;

        internal CaptureTextSource ExportTextSource =>
            global::XMAT.DataAbstractionLayer.CaptureTextSource.Of(
                _captureDataSource == CaptureDataSource.LoadedDataset
                    ? _loadedCaptureDataset
                    : _dataTable);
        private bool _initialized;
        private readonly ProxyPortPool _portPool;
        private readonly IProxyDeviceConfiguration _deviceConfiguration;
        private readonly Func<IWebServiceProxy> _proxyFactory;
        private readonly bool _usesDefaultProxyFactory;
        private readonly IGatewayCredentialStore _gatewayCredentialStore;
        private bool _deferProxyCreation;
        private ProxyPortPool.Reservation _portReservation;
        private ProxyPortPool.Reservation _pendingPortReservation;
        private string _portStatus;
        private Task _portChangeTask;
        private CancellationTokenSource _portChangeCancellation;

        public async Task<EProxyEnabledCheckResult> IsProxyEnabled()
        {
            EProxyEnabledCheckResult result = EProxyEnabledCheckResult.ConsoleUnreachable;
            if (_deviceType == DeviceType.XboxConsole)
            {
                if (!GDKXHelper.IsGDKXInstalled(false))
                { return EProxyEnabledCheckResult.DeviceIsXbox_NoGDKX; }

                if (!string.IsNullOrEmpty(DeviceName))
                {
                    result = await CaptureUtilities.IsXboxProxyEnabledAsync(DeviceName);
                }
            }
            else if (_deviceType == DeviceType.LocalPC)
            {
                result = InternetProxy.IsEnabled() ? EProxyEnabledCheckResult.ProxyEnabled : EProxyEnabledCheckResult.ProxyDisabled;
            }
            else if (_deviceType == DeviceType.GenericProxyDevice)
            {
                result = EProxyEnabledCheckResult.ProxyingGenericDevice;
            }

            return result;
        }

        public WebServiceDeviceCaptureController(string deviceName, DeviceType deviceType, bool readOnly)
            : this(deviceName, deviceType, readOnly, ProxyPortPool.Shared)
        {
        }

        // The optional classifier provider must return every assigned unicast IPv4 address and throw on failure.
        // A null policy gives a standalone controller its own isolated lists; the application
        // passes its shared policy so it is in place before Initialize wires the proxy.
        internal WebServiceDeviceCaptureController(
            string deviceName, DeviceType deviceType, bool readOnly, ProxyPortPool portPool,
            IProxyDeviceConfiguration deviceConfiguration = null,
            TimeSpan? scriptExecutionDeadline = null,
            Func<IEnumerable<IPAddress>> getClassifierIp4Addresses = null,
            TimeSpan? enableFailureProbeTimeout = null,
            HostListPolicy hostListPolicy = null,
            Func<IWebServiceProxy> proxyFactory = null,
            IGatewayCredentialStore gatewayCredentialStore = null)
        {
            _scriptExecutionDeadline =
                scriptExecutionDeadline ?? DefaultScriptExecutionDeadline;
            if (_scriptExecutionDeadline <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(scriptExecutionDeadline));
            }
            _enableFailureProbeTimeout =
                enableFailureProbeTimeout ?? DefaultEnableFailureProbeTimeout;
            if (_enableFailureProbeTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(enableFailureProbeTimeout));
            }

            _portPool = portPool;
            _deviceConfiguration = deviceConfiguration;
            _getClassifierIp4Addresses =
                getClassifierIp4Addresses ?? GetAssignedUnicastIp4Addresses;
            _proxyFactory = proxyFactory ?? (() => WebServiceProxy.CreateProxy());
            _usesDefaultProxyFactory = proxyFactory == null;
            _gatewayCredentialStore = gatewayCredentialStore ?? GatewayCredentialStores.CreateDefault();
            HostListPolicy = hostListPolicy ?? new HostListPolicy();
            DeviceName = deviceName;
            Shaping.Changed += (_, _) =>
            {
                NotifyPropertyChangesSafely(nameof(ShapingStatusText));
                ShapingMetadataChanged?.Invoke(this, EventArgs.Empty);
            };

            _deviceType = deviceType;
            _readOnly = readOnly;
            _parameters = new(this);
            _captureRows = new CaptureRowRegistry(_sourceId, ApplyResolvedProcess);

            ProxyConnections = new ProxyConnectionsCollection();
            ProcessFilter = ProcessFilterSpec.Empty;

            StatusFilterList = new ObservableCollection<CheckedListItem>();
            HostFilterList = new ObservableCollection<CheckedListItem>();
            MethodFilterList = new ObservableCollection<CheckedListItem>();
            WebSocketMessages = new WebSocketMessagesCollection();
            Scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
            Scripts[WebServiceCaptureScriptableEventType.SslConnectionRequest].EnabledAsync =
                RecheckSslConnectionsAsync;
            ScriptTypes = new ScriptTypeCollection(new Type[] { typeof(WebServiceCaptureScriptParams), typeof(ClientRequest), typeof(ServerResponse), typeof(HeaderCollection) });
            _uiUpdateQueue = new BatchedDispatcherQueue(
                Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher,
                UiUpdateBatchSize,
                ex => PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Capture UI update failed: {ex}"));
        }

        public void Initialize() => Initialize(false);

        internal bool ProxyTrustSetupRequired => _deferProxyCreation && _usesDefaultProxyFactory &&
            !WebServiceProxy.IsInitialized && !CertificateManager.HasUsableRoot();

        internal void Initialize(bool deferPortAllocation, bool deferProxyCreation = false)
        {
            if (_initialized)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_OPERATION_BUSY"));
            }
            _initialized = true;
            _deferProxyCreation = deferProxyCreation;
            CaptureMethod = WebServiceCaptureMethod.Method;
            _dataTable = (CaptureMethod as WebServiceCaptureMethod).WebProxyConnectionsTable;

            if (!_readOnly)
            {
                RestoreCurrentPort(deferPortAllocation);

                try
                {
                    if (!deferProxyCreation)
                        InitializeProxy();
                }
                catch
                {
                    _portReservation?.Dispose();
                    _portReservation = null;
                    throw;
                }
                if (!deferPortAllocation)
                {
                    RestorePendingPort();
                }
            }
        }

        private void InitializeProxy()
        {
            if (_webProxy != null)
                return;
            if (_deferProxyCreation && _usesDefaultProxyFactory &&
                !WebServiceProxy.InitializeExisting(PublicUtilities.StorageDirectoryPath))
                throw new CapturePrerequisiteException(CaptureOperationFailure.ProxyTrustRequired);
            var proxy = _proxyFactory();
            proxy.BypassList = BypassList;
            proxy.SslConnectionRequestPolicyAsync = WebProxy_ReceivedSslConnectionRequestAsync;
            proxy.CompletedSslConnectionRequest += WebProxy_CompletedSslConnectionRequest;
            proxy.WebRequestPolicyAsync = WebProxy_ReceivedWebRequestAsync;
            proxy.WebResponsePolicyAsync = WebProxy_ReceivedWebResponseAsync;
            if (proxy is WebServiceProxy streamingProxy)
            {
                streamingProxy.AutoResponder = AutoResponder;
                streamingProxy.WebResponseProgressAsync = WebProxy_WebResponseProgressAsync;
                streamingProxy.CleartextConnectEstablished +=
                    WebProxy_CleartextConnectEstablished;
                streamingProxy.RequestIntervention += (_, intervention) =>
                {
                    if (!_captureCallbacks.TryBegin(out var lease))
                    {
                        intervention.CaptureSucceeded = false;
                        return;
                    }
                    using (lease)
                        intervention.CaptureSucceeded = UpdateRequestInterventionRow(intervention);
                };
                streamingProxy.RequestEgressSelected += (_, egress) =>
                {
                    if (!_captureCallbacks.TryBegin(out var lease))
                    {
                        egress.CaptureSucceeded = false;
                        return;
                    }
                    using (lease)
                        egress.CaptureSucceeded = UpdateRequestEgressRow(egress);
                };
                streamingProxy.RequestEgressCorrected += (_, egress) =>
                {
                    if (!_captureCallbacks.TryBegin(out var lease))
                    {
                        egress.CaptureSucceeded = false;
                        return;
                    }
                    using (lease)
                    {
                        bool updated = UpdateRequestEgressRow(egress);
                        egress.CaptureSucceeded &= updated;
                        egress.FailureReported |= !updated;
                    }
                };
                streamingProxy.BufferedOriginResponseWritten += (_, response) =>
                {
                    if (!_captureCallbacks.TryBegin(out var lease)) return;
                    using (lease) UpdateResponseRow(response, ended: true);
                };
            }
            proxy.WebSocketMessage += WebProxy_WebSocketMessage;
            proxy.WebSocketClosed += WebProxy_WebSocketClosed;
            proxy.ConnectionClosed += WebProxy_ConnectionClosed;
            _webProxy = proxy;
        }

        internal void RestoreCurrentPort(bool deferAllocation)
        {
            if (_readOnly || _portReservation != null || (Port == 0 && deferAllocation))
            {
                return;
            }
            try
            {
                _portReservation = Port == 0
                    ? _portPool.ObtainPort(DeviceName)
                    : _portPool.ReservePort(Port, DeviceName);
                _parameters.Port = _portReservation.Port;
                RaisePropertyChange(nameof(Port));
                RaisePropertyChange(nameof(PortDescription));
                PortStatus = null;
            }
            catch (InvalidOperationException ex)
            {
                PortStatus = ex.Message;
                PublicUtilities.AppLog(LogLevel.ERROR, $"Cannot reserve proxy port for {DeviceName}: {ex}");
            }
        }

        internal void RestorePendingPort()
        {
            if (_readOnly || !HasPendingPort || _pendingPortReservation != null)
            {
                return;
            }
            if (PendingPort == Port)
            {
                _parameters.PendingPort = 0;
                return;
            }
            try
            {
                _pendingPortReservation = _portPool.ReservePort(PendingPort, DeviceName);
                PortStatus = Localization.GetLocalizedString("PROXY_PORT_PENDING", PendingPort);
            }
            catch (InvalidOperationException ex)
            {
                PortStatus = ex.Message;
                PublicUtilities.AppLog(LogLevel.ERROR, $"Cannot restore pending proxy port for {DeviceName}: {ex}");
            }
        }

        internal void QueuePortChange(UInt16 port, Action save)
        {
            QueuePortChangeAsync(port, () =>
            {
                save();
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        }

        internal async Task QueuePortChangeAsync(UInt16 port, Func<Task> save)
        {
            if (_readOnly || !CanBeginTransition)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_STOP_FIRST"));
            }
            if (port == Port)
            {
                await DiscardPortChangeAsync(save);
                return;
            }
            using var transition = BeginTransition();
            var replacement = _pendingPortReservation?.Port == port
                ? _pendingPortReservation : _portPool.ReservePort(port, DeviceName);
            var previous = _pendingPortReservation;
            var previousPort = PendingPort;
            _parameters.PendingPort = port;
            try
            {
                await save();
            }
            catch
            {
                _parameters.PendingPort = previousPort;
                if (!ReferenceEquals(previous, replacement))
                {
                    replacement.Dispose();
                }
                throw;
            }
            _pendingPortReservation = replacement;
            if (!ReferenceEquals(previous, replacement))
            {
                previous?.Dispose();
            }
            NotifyPortState();
            PortStatus = Localization.GetLocalizedString("PROXY_PORT_PENDING", port);
        }

        internal void DiscardPortChange(Action save)
        {
            DiscardPortChangeAsync(() =>
            {
                save();
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        }

        internal async Task DiscardPortChangeAsync(Func<Task> save)
        {
            if (_readOnly || IsRunning || IsTransitioning)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_STOP_FIRST"));
            }
            using var transition = BeginTransition();
            var previous = PendingPort;
            _parameters.PendingPort = 0;
            try
            {
                await save();
            }
            catch
            {
                _parameters.PendingPort = previous;
                throw;
            }
            _pendingPortReservation?.Dispose();
            _pendingPortReservation = null;
            PortStatus = null;
            NotifyPortState();
        }

        private void NotifyPortState()
        {
            RaisePropertyChange(nameof(Port));
            RaisePropertyChange(nameof(PortDescription));
            RaisePropertyChange(nameof(PendingPort));
            RaisePropertyChange(nameof(HasPendingPort));
            RaisePropertyChange(nameof(IsPortChangeInProgress));
            CommandManager.InvalidateRequerySuggested();
        }

        internal bool OwnsEndpoint(ProxyEndpoint endpoint) =>
            endpoint != null &&
            endpoint.Port == Port &&
            (string.Equals(ProxyEndpoint.NormalizeHost(endpoint.Host),
                ProxyEndpoint.NormalizeHost(_parameters.ProxyHost), StringComparison.OrdinalIgnoreCase) ||
             (_deviceType == DeviceType.LocalPC && IPAddress.TryParse(endpoint.Host, out var address) && IPAddress.IsLoopback(address)) ||
             PublicUtilities.GetMyIp4Addresses().Any(ip => ip.ToString() == endpoint.Host));

        // Unlike the UI address picker, classification must include gateway-less virtual, host-only and VPN adapters.
        private static IEnumerable<IPAddress> GetAssignedUnicastIp4Addresses() =>
            NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(networkInterface =>
                    networkInterface.GetIPProperties().UnicastAddresses)
                .Select(address => address.Address)
                .Where(address => address.AddressFamily ==
                    System.Net.Sockets.AddressFamily.InterNetwork)
                .ToArray();

        internal IProxyDeviceConfiguration CreateDeviceConfiguration(string targetAddress = null) =>
            _deviceConfiguration ?? (_deviceType switch
            {
                DeviceType.XboxConsole => new XboxProxyDeviceConfiguration(targetAddress ?? DeviceName),
                DeviceType.LocalPC => new PcProxyDeviceConfiguration(),
                _ => throw new NotSupportedException(Localization.GetLocalizedString("PROXY_PORT_MANUAL"))
            });

        internal async Task ApplyPortChangeAsync(
            string host, Action save, bool manualUpdateConfirmed = false)
        {
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            {
                throw new ArgumentException(Localization.GetLocalizedString("PROXY_NO_LOCAL_ADDRESS"), nameof(host));
            }
            using var transition = BeginTransition();
            if (_readOnly || _pendingPortReservation == null || PendingPort != _pendingPortReservation.Port)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_NO_PENDING"));
            }
            using var target = await ProxyDeviceOperations.AcquireAsync(_deviceType, DeviceName);
            using var cancellation = new CancellationTokenSource();
            _portChangeCancellation = cancellation;
            NotifyPortState();
            try
            {
                _portChangeTask = ApplyPortChangeCoreAsync(host, () =>
                {
                    save();
                    return Task.CompletedTask;
                }, manualUpdateConfirmed, () =>
                {
                    if (!CaptureAppModel.AppModel.TryBeginCaptureDataOperation(out var lease))
                        throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_OPERATION_BUSY"));
                    return lease;
                }, _deviceType == DeviceType.GenericProxyDevice ? null : CreateDeviceConfiguration(),
                    token: cancellation.Token);
                await _portChangeTask;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PortStatus = Localization.GetLocalizedString(
                    "PROXY_PORT_APPLY_FAILED",
                    Port,
                    CaptureUtilities.GetProxyOperationErrorMessage(ex));
                throw;
            }
            finally
            {
                _portChangeTask = null;
                _portChangeCancellation = null;
                NotifyPortState();
            }
        }

        internal void CancelPortChange() => _portChangeCancellation?.Cancel();

        private async Task ApplyPortChangeCoreAsync(
            string host, Func<Task> save, bool manualUpdateConfirmed,
            Func<IDisposable> acquireDataLease, IProxyDeviceConfiguration device,
            Func<ProxyConfiguration, bool> expectedConfiguration = null,
            Action committed = null, CancellationToken token = default)
        {
            var desired = new ProxyEndpoint(host, PendingPort);
            async Task Start()
            {
                var lease = acquireDataLease();
                using (lease)
                {
                    await StopProxyAsync();
                    await StartProxyCoreAsync(false, desired.Port);
                }
            }
            async Task Stop()
            {
                using var lease = acquireDataLease();
                await StopProxyAsync();
            }
            async Task Commit()
            {
                var previous = Port;
                var previousHost = _parameters.ProxyHost;
                _parameters.Port = desired.Port;
                _parameters.PendingPort = 0;
                _parameters.ProxyHost = host;
                try
                {
                    await save();
                }
                catch
                {
                    _parameters.Port = previous;
                    _parameters.PendingPort = desired.Port;
                    _parameters.ProxyHost = previousHost;
                    throw;
                }
                _portReservation?.Dispose();
                _portReservation = _pendingPortReservation;
                _pendingPortReservation = null;
                committed?.Invoke();
                NotifyPortState();
            }
            if (_deviceType == DeviceType.GenericProxyDevice)
            {
                if (!manualUpdateConfirmed)
                {
                    throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_MANUAL"));
                }
                await Start();
                try
                {
                    token.ThrowIfCancellationRequested();
                    await Commit();
                    PortStatus = Localization.GetLocalizedString("PROXY_PORT_MANUAL");
                }
                catch
                {
                    await Stop();
                    throw;
                }
                return;
            }
            var operation = new ProxyPortChangeOperation(
                device, Start, Stop, Commit,
                key => PortStatus = Localization.GetLocalizedString(key));
            await operation.ApplyAsync(OwnsEndpoint, desired, token, expectedConfiguration);
        }

        internal async Task ApplyPreparedPortChangeAsync(
            string host, Func<Task> save, Func<IDisposable> acquireDataLease,
            IProxyDeviceConfiguration device, Func<ProxyConfiguration, bool> expectedConfiguration,
            Action committed, CancellationToken cancellationToken)
        {
            if (_readOnly || _pendingPortReservation == null || PendingPort != _pendingPortReservation.Port)
                throw new CaptureProxyException(CaptureProxyFailure.NoPendingPort);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _portChangeCancellation = cancellation;
            NotifyPortState();
            try
            {
                _portChangeTask = ApplyPortChangeCoreAsync(host, save, true,
                    acquireDataLease, device, expectedConfiguration, committed, cancellation.Token);
                await _portChangeTask;
            }
            finally
            {
                _portChangeTask = null;
                _portChangeCancellation = null;
                NotifyPortState();
            }
        }

        internal void SetConfiguredProxyHost(string host)
        {
            _parameters.ProxyHost = host;
            RaisePropertyChange(nameof(ProxyHost));
        }

        internal void SetGatewayConfiguration(CaptureGatewayConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            DemandGatewayMutation();
            _parameters.SetGatewayConfiguration(configuration);
            NotifyGatewayConfigurationChanged();
        }

        internal void SetProxyOperationStatus(string key) => PortStatus = Localization.GetLocalizedString(key);

        public async Task<bool> CanCloseAsync()
        {
            if (IsTransitioning)
            {
                MessageWindow.Show(Localization.GetLocalizedString("PROXY_PORT_BUSY_CLOSE"));
                return false;
            }
            var disabled = true;
            var result = await CanCloseAsync(IsProxyEnabled, ShowDisableProxyPrompt,
                async () => { disabled = await DisableProxying(); });
            return result && disabled;
        }

        internal async Task<bool> CanCloseAsync(
            Func<Task<EProxyEnabledCheckResult>> checkProxyEnabledAsync,
            Func<bool?> confirmDisableProxy,
            Func<Task> disableProxyAsync)
        {
            if (_readOnly || !((PreferencesModel)CaptureMethod.PreferencesModel).PromptToDisableOnClose)
            {
                return true;
            }

            var proxyCheckResult = await checkProxyEnabledAsync();
            if (proxyCheckResult == EProxyEnabledCheckResult.ProxyEnabled)
            {
                var configuration = await CreateDeviceConfiguration().ReadAsync();
                if (configuration.State == ProxyConfigurationState.Enabled &&
                    OwnsEndpoint(configuration.Endpoint) && confirmDisableProxy() == true)
                {
                    await disableProxyAsync();
                }
            }

            return true;
        }

        private bool? ShowDisableProxyPrompt()
        {
            var disableProxy = new DisableDeviceOnCloseWindow
            {
                Owner = Application.Current.MainWindow,
                DataContext = this
            };

            return disableProxy.ShowDialog();
        }

        public async Task CloseAsync()
        {
            if (IsTransitioning)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_BUSY_CLOSE"));
            }
            CancelExistingFiddlerImport();
            if (!_readOnly)
            {
                await StopProxyAsync();
                _portReservation?.Dispose();
                _pendingPortReservation?.Dispose();
                _portReservation = null;
                _pendingPortReservation = null;
            }
            ClearAllCaptures();
        }

        internal bool DeletesStoredRowsOnClose => _captureDataSource == CaptureDataSource.ActiveTable &&
            _dataTable?.Dataset.HasRecords(new FieldValue<string>(WebServiceCaptureMethod.FieldKey_DeviceName, DeviceName)) == true;

        public void LoadCaptures(IEnumerable<IDataset> tables)
        {
            using (var bo = PublicUtilities.BlockingOperation())
            {
                LoadCaptureDataset(tables?.FirstOrDefault());
            }
        }

        internal void LoadCaptureDataset(IDataset dataset)
        {
            ApplyLoadedCaptures(PrepareLoadedCaptures(
                dataset,
                global::XMAT.DataAbstractionLayer.CaptureTextSource.Of(dataset),
                CancellationToken.None));
            NotifyLoadedCaptures();
        }

        internal LoadedCaptures PrepareLoadedCaptures(
            IDataset dataset,
            CaptureTextSource textSource,
            CancellationToken cancellationToken)
        {
            textSource ??= global::XMAT.DataAbstractionLayer.CaptureTextSource.Of(dataset);
            var connections = new ProxyConnectionsCollection();
            if (dataset != null)
            {
                foreach (var record in dataset.DataRecordsWhen(
                    new FieldValue<string>(WebServiceCaptureMethod.FieldKey_DeviceName, DeviceName)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    connections.AddFromDataRecord(
                        record,
                        true,
                        new CaptureRowKey(_sourceId, -1, record.RowId, checked(++_loadedIncarnation)),
                        textSource);
                }
            }
            return new(dataset, connections, new WebSocketMessagesCollection(),
                UpdateFilter(connections.Select(connection => connection.Status).Distinct().ToList()),
                UpdateFilter(connections.Select(connection => connection.Host).Distinct().ToList()),
                UpdateFilter(connections.Select(connection => connection.Method).Distinct().ToList()));
        }

        internal LoadedCaptures PrepareLoadedCaptures(IDataset dataset, CancellationToken cancellationToken) =>
            PrepareLoadedCaptures(
                dataset,
                global::XMAT.DataAbstractionLayer.CaptureTextSource.Of(dataset),
                cancellationToken);

        internal void ApplyLoadedCaptures(LoadedCaptures captures)
        {
            _captureRows.AdvanceGeneration();
            AdvanceSourceStamp();
            _captureDataSource = CaptureDataSource.LoadedDataset;
            _loadedCaptureDataset = captures.Dataset;
            ProxyConnections = captures.Connections;
            WebSocketMessages = captures.Messages;
            StatusFilterList = captures.StatusFilters;
            HostFilterList = captures.HostFilters;
            MethodFilterList = captures.MethodFilters;
            ProcessFilter = ProcessFilterSpec.Empty;
            _selectedConnectionModel = null;
            _selectedWebSocketMessage = null;
        }

        internal void NotifyLoadedCaptures()
        {
            RaisePropertyChange(nameof(ProxyConnections));
            RaisePropertyChange(nameof(WebSocketMessages));
            RaisePropertyChange(nameof(StatusFilterList));
            RaisePropertyChange(nameof(HostFilterList));
            RaisePropertyChange(nameof(MethodFilterList));
            RaisePropertyChange(nameof(ProcessFilter));
            RaisePropertyChange(nameof(SelectedConnectionModel));
            RaisePropertyChange(nameof(SelectedWebSocketMessage));
        }

        internal sealed record LoadedCaptures(
            IDataset Dataset, ProxyConnectionsCollection Connections, WebSocketMessagesCollection Messages,
            ObservableCollection<CheckedListItem> StatusFilters, ObservableCollection<CheckedListItem> HostFilters,
            ObservableCollection<CheckedListItem> MethodFilters);

        internal sealed record ImportedCaptures(
            ProxyConnectionsCollection Connections, ObservableCollection<CheckedListItem> HostFilters,
            ObservableCollection<CheckedListItem> StatusFilters, ObservableCollection<CheckedListItem> MethodFilters,
            int SkippedIncompleteFrames = 0, int SkippedMalformedHeaderLines = 0,
            ImportedCaptureSource? Source = null, NetworkShapingMetadata Shaping = null,
            bool HarPagesDropped = false, int HarNormalizedEntries = 0,
            int HarTimingUnavailableEntries = 0, int HarSkippedWebSocketEntries = 0);

        internal bool LastImportSkippedData { get; private set; }
        internal bool LastImportHarPagesDropped { get; private set; }
        internal int LastImportHarNormalizedEntries { get; private set; }
        internal int LastImportHarTimingUnavailableEntries { get; private set; }
        internal int LastImportHarSkippedWebSocketEntries { get; private set; }

        internal void ApplyImportedCaptures(ImportedCaptures captures, IDataTable table, bool clearMessages = false)
        {
            LastImportSkippedData = captures.SkippedIncompleteFrames > 0 || captures.SkippedMalformedHeaderLines > 0;
            LastImportHarPagesDropped = captures.HarPagesDropped;
            LastImportHarNormalizedEntries = captures.HarNormalizedEntries;
            LastImportHarTimingUnavailableEntries = captures.HarTimingUnavailableEntries;
            LastImportHarSkippedWebSocketEntries = captures.HarSkippedWebSocketEntries;
            PrepareForActiveCaptureData();
            _dataTable = table;
            ProxyConnections = captures.Connections;
            HostFilterList = captures.HostFilters;
            StatusFilterList = captures.StatusFilters;
            MethodFilterList = captures.MethodFilters;
            ProcessFilter = ProcessFilterSpec.Empty;
            _selectedConnectionModel = null;
            if (captures.Source is { } source)
                LoadedCaptureDatabaseRegistry.AssignImported(this, source);
            ReplaceShapingHistory(captures.Shaping);
            if (clearMessages)
            {
                WebSocketMessages = new WebSocketMessagesCollection();
                _selectedWebSocketMessage = null;
            }
        }

        internal void ReplaceLoadedCapturesFrom(
            WebServiceDeviceCaptureController source)
        {
            ArgumentNullException.ThrowIfNull(source);
            _captureRows.AdvanceGeneration();
            AdvanceSourceStamp();
            _captureDataSource = source._captureDataSource;
            _loadedCaptureDataset = source._loadedCaptureDataset;
            ProxyConnections = source.ProxyConnections;
            WebSocketMessages = source.WebSocketMessages;
            StatusFilterList = source.StatusFilterList;
            HostFilterList = source.HostFilterList;
            MethodFilterList = source.MethodFilterList;
            ProcessFilter = source.ProcessFilter;
            _importedShaping = source._importedShaping;
            _selectedConnectionModel = null;
            _selectedWebSocketMessage = null;
            NotifyPropertyChangesSafely(
                nameof(ProxyConnections),
                nameof(WebSocketMessages),
                nameof(StatusFilterList),
                nameof(HostFilterList),
                nameof(MethodFilterList),
                nameof(ProcessFilter),
                nameof(ShapingStatusText),
                nameof(SelectedConnectionModel),
                nameof(SelectedWebSocketMessage));
        }

        internal IEnumerable<IDataRecord> GetCaptureRecords()
        {
            var dataset = _captureDataSource == CaptureDataSource.LoadedDataset
                ? _loadedCaptureDataset
                : _dataTable?.Dataset;
            if (dataset == null)
            {
                return Enumerable.Empty<IDataRecord>();
            }

            return dataset.DataRecordsWhen(
                new FieldValue<string>(
                    WebServiceCaptureMethod.FieldKey_DeviceName,
                    DeviceName));
        }

        internal void ImportCapturesToTable(
            string deviceName,
            IDataTable dataTable,
            CancellationToken cancelToken)
        {
            PrepareForActiveCaptureData();

            if (ProxyConnections == null)
                return;

            IDataset dataset = dataTable.Dataset;
            using (dataset as IDisposable)
            {
                IFieldDefinition[] fields = dataset.FieldDefs.ToArray();
                foreach (var fiddlerProxyConnectionModel in ProxyConnections)
                {
                    cancelToken.ThrowIfCancellationRequested();
                    fiddlerProxyConnectionModel.RecordRowId = dataTable.AddRow(
                        fiddlerProxyConnectionModel.ToDataTableValues(deviceName, fields));
                }
            }
        }

        internal void EnableProxyingPC()
        {
            switch (_deviceType)
            {
                case DeviceType.LocalPC:
                    var configuration = InternetProxy.ReadConfiguration();
                    configuration.RequireKnown();
                    var desired = new ProxyEndpoint("127.0.0.1", Port);
                    if (configuration.State == ProxyConfigurationState.Enabled &&
                        !configuration.Endpoint.Matches(desired))
                    {
                        throw new InvalidOperationException(
                            Localization.GetLocalizedString("PROXY_ENDPOINT_CONFLICT", configuration.Endpoint, desired));
                    }
                    InternetProxy.Enable("127.0.0.1", Port);
                    break;

                default:
                    throw new NotImplementedException(Localization.GetLocalizedString("PROXY_ERROR_DEVICE_TYPE_PC"));
            }
        }

        internal async Task<bool> EnableProxyingXbox(string sourceAddress)
        {
            if (!GDKXHelper.IsGDKXInstalled(true))
            { return false; }

            using var target = await ProxyDeviceOperations.AcquireAsync(_deviceType, DeviceName);
            var configuration = await CreateDeviceConfiguration().ReadAsync();
            configuration.RequireKnown();
            if (configuration.State == ProxyConfigurationState.Enabled)
            {
                var desired = new ProxyEndpoint(sourceAddress, Port);
                if (configuration.Endpoint.Matches(desired))
                {
                    _parameters.ProxyHost = sourceAddress;
                    PortStatus = Localization.GetLocalizedString("PROXY_PORT_APPLIED");
                    return true;
                }
                throw new InvalidOperationException(
                    Localization.GetLocalizedString("PROXY_ENDPOINT_CONFLICT", configuration.Endpoint, desired));
            }

            switch (_deviceType)
            {
                case DeviceType.XboxConsole:
                    if (MessageWindow.Show(
                        Localization.GetLocalizedString("PROXY_ERROR_RESTART_DESC"),
                        Localization.GetLocalizedString("PROXY_ERROR_RESTART_REQUIRED"),
                        MessageBoxButton.OKCancel,
                        MessageBoxImage.Exclamation,
                        labels: new MessageLabels(Localization.GetLocalizedString("PROXY_ERROR_RESTART_ACTION"))) != MessageBoxResult.OK)
                    {
                        return false;
                    }

                    // TODO: async this, it hangs the UI if the Xbox is not connected
                    _parameters.ProxyHost = sourceAddress;
                    PortStatus = Localization.GetLocalizedString("PROXY_PORT_ENABLING");
                    return await EnableXboxProxyOrReportFailureAsync(
                        () => CaptureUtilities.EnableXboxProxyAsync(DeviceName, sourceAddress, Port),
                        () => MessageWindow.Show(
                            Localization.GetLocalizedString("PROXY_ERROR_CONNECTION_DESC"),
                            Localization.GetLocalizedString("PROXY_ERROR_CONNECTION"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Error));

                default:
                    throw new NotImplementedException(Localization.GetLocalizedString("PROXY_ERROR_DEVICE_TYPE_XBOX"));
            }
        }

        // A failed setup must report false so the caller rolls the listener back.
        internal static async Task<bool> EnableXboxProxyOrReportFailureAsync(
            Func<Task<bool>> enableXboxProxyAsync,
            Action showFailure)
        {
            if (await enableXboxProxyAsync())
            {
                return true;
            }

            showFailure();
            return false;
        }

        internal Task<bool> DisableProxying() => DisableProxying(description =>
            MessageWindow.Show(
                description,
                Localization.GetLocalizedString("PROXY_ERROR_RESTART_REQUIRED"),
                MessageBoxButton.OKCancel,
                MessageBoxImage.Exclamation,
                labels: new MessageLabels(Localization.GetLocalizedString("PROXY_DISABLE_ACTION"))) == MessageBoxResult.OK);

        internal async Task<bool> DisableProxying(Func<string, bool> confirmDisableXboxProxy)
        {
            try
            {
                using var target = await ProxyDeviceOperations.AcquireAsync(_deviceType, DeviceName);
                if (_deviceType == DeviceType.GenericProxyDevice)
                {
                    PortStatus = Localization.GetLocalizedString("PROXY_PORT_MANUAL");
                    return true;
                }

                if (_deviceType == DeviceType.LocalPC)
                {
                    // Recovery must freshly classify and settle the lease even if an earlier snapshot appeared disabled or changed.
                    await CreateDeviceConfiguration().DisableAsync(
                        new ProxyEndpoint("127.0.0.1", Port));
                    PortStatus = Localization.GetLocalizedString("PROXY_DISABLE_CONFIRMED");
                    return true;
                }

                if (_deviceType == DeviceType.XboxConsole &&
                    _deviceConfiguration == null && !GDKXHelper.IsGDKXInstalled(true))
                {
                    PortStatus = Localization.GetLocalizedString("PROXY_DISABLE_FAILED");
                    return false;
                }

                var device = CreateDeviceConfiguration();
                var current = await device.ReadAsync();
                if (current.State == ProxyConfigurationState.Unreachable)
                {
                    current.RequireKnown();
                }
                if (current.State == ProxyConfigurationState.Disabled)
                {
                    PortStatus = Localization.GetLocalizedString("PROXY_DISABLED");
                    return true;
                }
                if (_deviceType == DeviceType.XboxConsole)
                {
                    var description = current.State == ProxyConfigurationState.Unknown
                        ? Localization.GetLocalizedString("PROXY_DISABLE_UNKNOWN_CONFIRM")
                        : !OwnsEndpoint(current.Endpoint)
                            ? Localization.GetLocalizedString("PROXY_DISABLE_FOREIGN_CONFIRM", current.Endpoint)
                            : Localization.GetLocalizedString("PROXY_ERROR_RESTART_DESC");
                    if (!confirmDisableXboxProxy(description))
                    {
                        return false;
                    }
                }

                await device.DisableAsync();
                PortStatus = Localization.GetLocalizedString("PROXY_DISABLE_REQUESTED");
                return true;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PortStatus = Localization.GetLocalizedString("PROXY_DISABLE_FAILED");
                throw;
            }
        }

        public void ShowGenericProxyDetails()
        {
            // TODO: Support machine with multiple local IPs
            IPAddress address = Breakpoints.Configuration.LocalTestCapture
                ? IPAddress.Loopback
                : PublicUtilities.GetMyIp4Addresses().First();
            MessageWindow.Show(Localization.GetLocalizedString("GENERIC_DEVICE_PROXY_INFO_MESSAGE", address.ToString(), Port, PublicUtilities.StorageDirectoryPath), Localization.GetLocalizedString("GENERIC_DEVICE_PROXY_INFO_CAPTION"), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        internal Task StartProxyAsync(bool bShowProxyInformation) =>
            StartProxyAsync(bShowProxyInformation, CaptureStartIntent.Unarmed);

        // Breakpoint arming is explicit and fails before listener startup.
        internal async Task StartProxyAsync(bool bShowProxyInformation, CaptureStartIntent intent)
        {
            if (!Enum.IsDefined(intent))
            {
                throw new ArgumentOutOfRangeException(nameof(intent));
            }
            if (_readOnly || HasPendingPort)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_PORT_PENDING_START"));
            }
            if (_portReservation == null)
            {
                RestoreCurrentPort(false);
            }
            if (_portReservation == null)
            {
                throw new InvalidOperationException(PortStatus);
            }
            await StartProxyCoreAsync(bShowProxyInformation, Port, intent);
        }

        // Callers hold the lifecycle-owned lease until replay ends; stop or rebind cancels it.
        internal ManagedReplayRouteLease AcquireManagedReplayRoute()
        {
            if (UsesUpstreamGateway)
            {
                return null;
            }
            lock (_managedReplayRouteGate)
            {
                return _managedReplayRoute?.Acquire();
            }
        }

        internal bool TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor descriptor)
        {
            if (UsesUpstreamGateway)
            {
                descriptor = null;
                return false;
            }
            lock (_managedReplayRouteGate)
            {
                if (_managedReplayRoute is { IsCurrent: true } route)
                {
                    descriptor = new(
                        route.CaptureId,
                        route.RunId,
                        route.Proxy.ToString(),
                        route.ListenAddress.ToString());
                    return true;
                }
            }

            descriptor = null;
            return false;
        }

        // Observation exposes only current run availability; it acquires or probes nothing.
        internal (Guid? RunId, bool EligibleListener) ObserveManagedReplayRoute()
        {
            if (UsesUpstreamGateway)
            {
                return (null, false);
            }
            lock (_managedReplayRouteGate)
            {
                if (_managedReplayRoute is { IsCurrent: true } route)
                {
                    return (route.RunId, true);
                }

                return (null, !(IsRunning && _webProxy is WebServiceProxy { IsProxyEnabled: true } proxy &&
                    proxy.ListenAddress is IPAddress listen && ManagedReplayRouteHost(listen) == null));
            }
        }

        private void PublishManagedReplayRoute()
        {
            if (UsesUpstreamGateway)
            {
                return;
            }
            // The port that the listener is bound to, not the configured one: they differ once the setting changes.
            if (_webProxy is not WebServiceProxy proxy || !proxy.IsProxyEnabled ||
                proxy.ListenAddress is not IPAddress listen || ManagedReplayRouteHost(listen) is not string host ||
                proxy.ListenPort is not (> 0 and int port) ||
                !ReplayProxy.TryParse($"http://{host}:{port}", out ReplayProxy endpoint))
            {
                return;
            }

            // Managed connections use the active run's normal pipeline.
            Guid runId = proxy.RunId;
            var route = new ManagedReplayRouteState(
                _sourceId,
                runId,
                endpoint,
                (hop, client, _) => ValueTask.FromResult<ManagedReplayStream>(
                    proxy.OpenManagedConnection(runId, hop, client ?? ManagedReplayClients.Current)),
                listen);
            ManagedReplayRouteState previous;
            lock (_managedReplayRouteGate)
            {
                previous = _managedReplayRoute;
                _managedReplayRoute = route;
            }

            previous?.Invalidate();
        }

        // Wildcards map to IPv4 loopback; specific non-loopback listeners have no managed route.
        private static string ManagedReplayRouteHost(IPAddress listen)
        {
            IPAddress address = listen.IsIPv4MappedToIPv6 ? listen.MapToIPv4() : listen;
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                return "127.0.0.1";
            }

            if (!IPAddress.IsLoopback(address))
            {
                return null;
            }

            return address.Equals(IPAddress.IPv6Loopback) ? "[::1]" : address.ToString();
        }

        private void InvalidateManagedReplayRoute()
        {
            ManagedReplayRouteState route;
            lock (_managedReplayRouteGate)
            {
                route = _managedReplayRoute;
                _managedReplayRoute = null;
            }

            route?.Invalidate();
        }

        private async Task StartProxyCoreAsync(
            bool bShowProxyInformation, UInt16 port, CaptureStartIntent intent = CaptureStartIntent.Unarmed)
        {
            // The breakpoint configuration stays as this start read it until the start ends.
            _startingProxy = true;
            try
            {
                await StartListeningAsync(port, intent);
            }
            finally
            {
                _startingProxy = false;
            }

            if (bShowProxyInformation)
            {
                ShowGenericProxyDetails();
            }
        }

        private async Task StartListeningAsync(UInt16 port, CaptureStartIntent intent)
        {
            if (_failedStartCleanupPending)
            {
                // The last start failed while its proxy was still stopping; finish that cleanup first.
                await StopProxyAsync();
            }
            if (_breakpointRun != null)
            {
                // The last stop has not finished ending its breakpoint run.
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_OPERATION_BUSY"));
            }

            BreakpointConfiguration breakpoints = Breakpoints.Configuration;
            bool arm = intent == CaptureStartIntent.ArmBreakpoints;
            if (!_parameters.TryGetGatewayConfiguration(out CaptureGatewayConfiguration gateway, out _))
            {
                throw new CapturePrerequisiteException(CaptureOperationFailure.GatewayConfigurationInvalid);
            }
            if (arm && !IsBreakpointConfigurationEligible(breakpoints))
            {
                throw new CapturePrerequisiteException(CaptureOperationFailure.BreakpointsUnavailable);
            }

            InitializeProxy();
            if (arm && _webProxy is not WebServiceProxy)
            {
                throw new CapturePrerequisiteException(CaptureOperationFailure.BreakpointsUnavailable);
            }
            var options = new WebServiceProxyOptions(gateway)
            {
                LogFilePath = $"{DeviceName.Replace(" ", "")}-wspe.log",
                Port = port,
                Shaping = Shaping,
                BodyTimeoutSeconds = BodyTimeoutSeconds,
                ListenAddress = breakpoints.LocalTestCapture ? IPAddress.Loopback : null,
                GatewayCredentialStore = _gatewayCredentialStore,
                KnownLocalListenerPorts = _portPool.GetReservedPorts(),
            };

            _captureCallbacks.StartAccepting();
            try
            {
                _uiUpdateQueue.StartAccepting();
            }
            catch
            {
                await _captureCallbacks.StopAcceptingAndWaitAsync();
                throw;
            }
            _captureCallbackCancellationTokenSource?.Dispose();
            _captureCallbackCancellationTokenSource = new CancellationTokenSource();
            BreakpointRun run = null;
            if (arm)
            {
                run = _breakpointRun = new BreakpointRun(breakpoints, RevokeAsync);
                options.RequestBreakpoints = run.Queue;
                options.BreakpointCaptureEnding = run.Ending.Token;
                options.RunId = run.Operator.RunId;
            }
            try
            {
                await _webProxy.StartProxyAsync(
                    options,
                    _captureCallbackCancellationTokenSource.Token);
            }
            catch
            {
                await CleanUpAfterFailedStartAsync();
                throw;
            }

            // Publish before announcing start so an observer-triggered stop can withdraw it.
            PublishManagedReplayRoute();
            IsRunning = true;
            if (run != null)
            {
                ArmBreakpointRun(run, port);
            }
        }

        // Runs while the startup exception is propagating. Every step is attempted and logged on
        // failure so a secondary cleanup error never masks the startup error. As in a stop, the proxy
        // may complete the capture of streams that it already forwarded, so the callbacks stay open
        // until it has stopped. If it is still stopping after the capture budget, the callbacks, the
        // UI queue and their cancellation all stay open, and the next stop (also the one that a later
        // start runs first) finishes the cleanup.
        private async Task CleanUpAfterFailedStartAsync()
        {
            // First, so an armed run takes no pause or decision while its proxy stops.
            await RevokeBreakpointRunAsync();
            if (await TryStopProxyAfterFailedStartAsync())
            {
                var callbacksDrained = _captureCallbacks.StopAcceptingAndWaitAsync();
                await TryCleanupStepAsync(
                    () => _captureCallbackCancellationTokenSource.CancelAsync(),
                    "cancel capture callbacks");
                await TryCleanupStepAsync(
                    () => WaitForCaptureCallbacksAsync(callbacksDrained, null, Stopwatch.StartNew()),
                    "drain capture callbacks");
                await TryCleanupStepAsync(() => _uiUpdateQueue.CompleteAndDrainAsync(), "drain the UI queue");
                DisposeCaptureCallbackCancellation();
                await FinishBreakpointRunAsync();
            }
            else
            {
                _failedStartCleanupPending = true;
            }

            // The toggle's checked state follows IsRunning one-way, so it must be told to
            // re-read the unchanged value or it keeps the state the click gave it.
            RaisePropertyChange(nameof(IsRunning));
            CommandManager.InvalidateRequerySuggested();
        }

        // True only when no admitted stream can still call back into the capture.
        private async Task<bool> TryStopProxyAfterFailedStartAsync()
        {
            try
            {
                if (await WaitForProxyStopAsync(_webProxy.StopProxyAsync()))
                {
                    return true;
                }
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    "Cleanup after a failed proxy start: the proxy is still stopping, so its capture stays open " +
                    "until the next stop.");
                return false;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Cleanup after a failed proxy start could not stop the proxy: {ex}");
                return (_webProxy as WebServiceProxy)?.HasUnfinishedRunWork != true;
            }
        }

        private static async Task TryCleanupStepAsync(Func<Task> step, string description)
        {
            try
            {
                await step();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Cleanup after a failed proxy start could not {description}: {ex}");
            }
        }

        // Retain the listener when a device write may have succeeded despite a reported failure.
        internal async Task EnableDeviceProxyingOrRollBackAsync(Func<Task<bool>> enableDevice)
        {
            var enabled = false;
            var activationPort = Port;
            var activationProxyHost = _parameters.ProxyHost;
            PortStatus = null;
            try
            {
                enabled = await enableDevice();
            }
            catch (ProxyActivationUncertainException ex)
            {
                PortStatus = ex.Message;
                throw;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                await HandleFailedDeviceSetupAsync(
                    activationPort,
                    activationProxyHost);
                throw;
            }

            if (!enabled)
            {
                await HandleFailedDeviceSetupAsync(
                    activationPort,
                    activationProxyHost);
            }
        }

        private async Task HandleFailedDeviceSetupAsync(
            ushort activationPort,
            string activationProxyHost)
        {
            if (_deviceType == DeviceType.LocalPC &&
                await LocalPcListenerMayStillBeUsedAsync(
                    activationPort,
                    activationProxyHost))
            {
                PortStatus = Localization.GetLocalizedString(
                    "PROXY_ENABLE_LISTENER_KEPT");
                return;
            }
            await TryStopProxyAfterFailedDeviceSetupAsync();
            PortStatus = Localization.GetLocalizedString("PROXY_ENABLE_FAILED");
        }

        private async Task<bool> LocalPcListenerMayStillBeUsedAsync(
            ushort activationPort,
            string activationProxyHost)
        {
            var timeout = Stopwatch.StartNew();
            Task probeTask = null;
            try
            {
                Task<ProxyConfiguration> readTask =
                    CreateDeviceConfiguration().ReadAsync();
                probeTask = readTask;
                ProxyConfiguration configuration = await readTask.WaitAsync(
                    RemainingEnableFailureProbeTime(timeout));
                if (configuration == null ||
                    configuration.State is ProxyConfigurationState.Unknown or
                        ProxyConfigurationState.Unreachable)
                {
                    return true;
                }
                if (configuration.State == ProxyConfigurationState.Disabled)
                {
                    return false;
                }
                if (configuration.Endpoint == null)
                {
                    return true;
                }
                if (configuration.Endpoint.Port != activationPort)
                {
                    return false;
                }

                IPAddress address = null;
                if (IPAddress.TryParse(
                        configuration.Endpoint.Host?.Trim().Trim('[', ']'),
                        out var parsedAddress))
                {
                    address = parsedAddress.IsIPv4MappedToIPv6
                        ? parsedAddress.MapToIPv4()
                        : parsedAddress;
                }
                string host = address?.ToString() ??
                    ProxyEndpoint.NormalizeHost(configuration.Endpoint.Host);
                if (string.Equals(
                        host,
                        NormalizeClassifierHost(activationProxyHost),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (address == null)
                {
                    return true;
                }
                if (IPAddress.IsLoopback(address))
                {
                    return true;
                }
                Task<IPAddress[]> addressesTask = Task.Run(
                    () => _getClassifierIp4Addresses().ToArray());
                probeTask = addressesTask;
                IPAddress[] localAddresses = await addressesTask.WaitAsync(
                    RemainingEnableFailureProbeTime(timeout));
                return localAddresses.Any(local =>
                    {
                        if (local.IsIPv4MappedToIPv6)
                        {
                            local = local.MapToIPv4();
                        }
                        return local.Equals(address);
                    });
            }
            catch (TimeoutException)
            {
                ObserveAbandonedTask(probeTask);
                return true;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return true;
            }
        }

        private TimeSpan RemainingEnableFailureProbeTime(Stopwatch timeout)
        {
            TimeSpan remaining = _enableFailureProbeTimeout - timeout.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException();
            }
            return remaining;
        }

        private static string NormalizeClassifierHost(string host)
        {
            if (IPAddress.TryParse(
                    host?.Trim().Trim('[', ']'),
                    out var address))
            {
                return (address.IsIPv4MappedToIPv6
                    ? address.MapToIPv4()
                    : address).ToString();
            }
            return ProxyEndpoint.NormalizeHost(host);
        }

        private async Task TryStopProxyAfterFailedDeviceSetupAsync()
        {
            try
            {
                await StopProxyAsync();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Rolling back the proxy after device setup failed also failed: {ex}");
            }
        }

        internal async Task StopProxyAsync(
            IProgress<WebProxyStopProgress> progress = null)
        {
            InvalidateManagedReplayRoute();
            await RevokeBreakpointRunAsync();
            if (_webProxy == null)
            {
                await FinishBreakpointRunAsync();
                IsRunning = false;
                return;
            }

            var stopStopwatch = Stopwatch.StartNew();
            WebServiceProxy concreteProxy = _webProxy as WebServiceProxy;
            ClientProcessResolver resolver = concreteProxy?.ProcessResolver ?? ProcessResolverOverride;
            Guid runId = concreteProxy?.RunId ?? _activeRun;
            if (resolver != null && runId != Guid.Empty)
            {
                resolver.SealRun(runId);
            }
            Task proxyStopped;
            try
            {
                proxyStopped = _webProxy.StopProxyAsync(progress);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                if (resolver != null && runId != Guid.Empty)
                {
                    resolver.UnsealRun(runId);
                }
                throw;
            }
            // The proxy completes the capture of every stream that it already forwarded before its stop ends, so the
            // capture callbacks stay open until then.
            Exception proxyStopException = null;
            var listenerStopped = false;
            bool proxyFinished;
            try
            {
                proxyFinished = await WaitForProxyStopAsync(proxyStopped);
                listenerStopped = proxyFinished;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                // A stop that failed has not necessarily ended the run's work, which may still complete its rows.
                proxyFinished = concreteProxy?.HasUnfinishedRunWork != true;
                proxyStopException = ex;
            }
            if (!proxyFinished)
            {
                // Still finalizing: the callbacks stay open, so a retried stop still records those streams.
                if (resolver != null && runId != Guid.Empty)
                {
                    resolver.UnsealRun(runId);
                }
                if (proxyStopException != null)
                {
                    ExceptionDispatchInfo.Capture(proxyStopException).Throw();
                }
                throw CaptureBudgetExceeded();
            }
            var callbacksDrained = _captureCallbacks.StopAcceptingAndWaitAsync();
            if (_captureCallbackCancellationTokenSource != null)
            {
                await _captureCallbackCancellationTokenSource.CancelAsync();
            }

            try
            {
                await WaitForCaptureCallbacksAsync(callbacksDrained, progress, stopStopwatch);
            }
            catch
            {
                if (!listenerStopped && resolver != null && runId != Guid.Empty)
                {
                    resolver.UnsealRun(runId);
                }
                throw;
            }

            if (proxyStopException != null)
            {
                if (resolver != null && runId != Guid.Empty)
                {
                    resolver.UnsealRun(runId);
                }
                ExceptionDispatchInfo.Capture(proxyStopException).Throw();
            }

            if (resolver != null && runId != Guid.Empty)
            {
                try
                {
                    await resolver.DrainAsync(runId);
                }
                catch (TimeoutException)
                {
                    PublicUtilities.AppLog(
                        LogLevel.WARN,
                        "Client process resolution did not drain before capture stopped.");
                }
            }
            if (_activeRun != Guid.Empty)
            {
                _captureRows.FinishRun(_activeRun);
                _activeRun = Guid.Empty;
            }

            var uiDrainStopwatch = Stopwatch.StartNew();
            var uiUpdatesDrained = _uiUpdateQueue.CompleteAndDrainAsync();
            await WaitForUiUpdatesAsync(
                uiUpdatesDrained,
                progress,
                stopStopwatch);
            PublicUtilities.AppLog(
                LogLevel.INFO,
                $"Capture UI updates drained in {uiDrainStopwatch.Elapsed}.");

            DisposeCaptureCallbackCancellation();
            await FinishBreakpointRunAsync();
            _failedStartCleanupPending = false;
            IsRunning = false;
            if (resolver != null && runId != Guid.Empty)
            {
                resolver.ReleaseRun(runId);
            }
            PublicUtilities.AppLog(
                LogLevel.INFO,
                $"Web proxy capture stopped in {stopStopwatch.Elapsed}.");
        }

        private async Task WaitForCaptureCallbacksAsync(
            Task callbacksDrained,
            IProgress<WebProxyStopProgress> progress,
            Stopwatch stopStopwatch)
        {
            var callbackStopwatch = Stopwatch.StartNew();
            TimeSpan timeout = CaptureCallbackDrainTimeoutOverride ?? CaptureCallbackDrainTimeout;
            using var timerCancellation = new CancellationTokenSource();
            Task timeoutTask = Task.Delay(timeout, timerCancellation.Token);
            try
            {
                while (!callbacksDrained.IsCompleted)
                {
                    progress?.Report(new WebProxyStopProgress(
                        WebProxyStopPhase.WaitingForCallbacks,
                        stopStopwatch.Elapsed,
                        _captureCallbacks.ActiveOperationCount,
                        _uiUpdateQueue.PendingCount));

                    using var updateCancellation = new CancellationTokenSource();
                    Task completed;
                    try
                    {
                        completed = await Task.WhenAny(
                            callbacksDrained,
                            timeoutTask,
                            Task.Delay(ProgressUpdateInterval, updateCancellation.Token));
                    }
                    finally
                    {
                        await updateCancellation.CancelAsync();
                    }
                    if (completed == timeoutTask)
                    {
                        throw new TimeoutException();
                    }
                }

                await callbacksDrained;
                progress?.Report(new WebProxyStopProgress(
                    WebProxyStopPhase.WaitingForCallbacks,
                    stopStopwatch.Elapsed,
                    0,
                    _uiUpdateQueue.PendingCount));
                PublicUtilities.AppLog(
                    LogLevel.INFO,
                    $"Capture callbacks drained in {callbackStopwatch.Elapsed}.");
            }
            catch (TimeoutException ex)
            {
                var timeoutSeconds = (int)timeout.TotalSeconds;
                throw new TimeoutException(
                    Localization.GetLocalizedString(
                        "PROXY_CAPTURE_CALLBACK_TIMEOUT",
                        timeoutSeconds),
                    ex);
            }
            finally
            {
                await timerCancellation.CancelAsync();
            }
        }

        // Waits for a proxy stop, which ends only after the proxy has completed the capture of every stream it forwarded.
        // Their WebResponse scripts share the proxy's stop budget and are cut short when it runs out
        // (each row is saved before its script runs); this capture budget is the backstop.
        // Returns false if the proxy still has not stopped after another budget, and rethrows its failure.
        private async Task<bool> WaitForProxyStopAsync(Task proxyStopped)
        {
            TimeSpan budget = CaptureCallbackDrainTimeoutOverride ?? CaptureCallbackDrainTimeout;
            using var timerCancellation = new CancellationTokenSource();
            try
            {
                if (await Task.WhenAny(
                    proxyStopped,
                    Task.Delay(budget, timerCancellation.Token)) != proxyStopped)
                {
                    if (_captureCallbackCancellationTokenSource != null)
                    {
                        await _captureCallbackCancellationTokenSource.CancelAsync();
                    }
                    if (await Task.WhenAny(
                        proxyStopped,
                        Task.Delay(budget, timerCancellation.Token)) != proxyStopped)
                    {
                        return false;
                    }
                }
                await proxyStopped;
                return true;
            }
            finally
            {
                await timerCancellation.CancelAsync();
            }
        }

        private TimeoutException CaptureBudgetExceeded() =>
            new(Localization.GetLocalizedString(
                "PROXY_CAPTURE_CALLBACK_TIMEOUT",
                (int)(CaptureCallbackDrainTimeoutOverride ?? CaptureCallbackDrainTimeout).TotalSeconds));

        private async Task WaitForUiUpdatesAsync(
            Task uiUpdatesDrained,
            IProgress<WebProxyStopProgress> progress,
            Stopwatch stopStopwatch)
        {
            while (!uiUpdatesDrained.IsCompleted)
            {
                progress?.Report(new WebProxyStopProgress(
                    WebProxyStopPhase.DrainingUiUpdates,
                    stopStopwatch.Elapsed,
                    0,
                    _uiUpdateQueue.PendingCount));
                using var updateCancellation = new CancellationTokenSource();
                try
                {
                    await Task.WhenAny(
                        uiUpdatesDrained,
                        Task.Delay(ProgressUpdateInterval, updateCancellation.Token));
                }
                finally
                {
                    await updateCancellation.CancelAsync();
                }
            }

            await uiUpdatesDrained;
            progress?.Report(new WebProxyStopProgress(
                WebProxyStopPhase.DrainingUiUpdates,
                stopStopwatch.Elapsed,
                0,
                0));
        }

        private void DisposeCaptureCallbackCancellation()
        {
            _captureCallbackCancellationTokenSource?.Dispose();
            _captureCallbackCancellationTokenSource = null;
        }

        internal IDisposable BeginTransition()
        {
            if (!CanBeginTransition)
            {
                throw new InvalidOperationException("The proxy cannot begin another transition.");
            }

            IsTransitioning = true;
            return new TransitionLease(this);
        }

        internal IDisposable BeginStopTransition()
        {
            if (!CanBeginStopTransition)
            {
                throw new InvalidOperationException(
                    "The proxy cannot begin a stop transition.");
            }

            IsTransitioning = true;
            return new TransitionLease(this);
        }

        internal IDisposable BeginDeviceTransition()
        {
            if (_readOnly || IsTransitioning)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_OPERATION_BUSY"));
            }
            IsTransitioning = true;
            return new TransitionLease(this);
        }

        private IDataRecord DataRecordFromRow(Int64 rowId)
        {
            using IDisposable read = (_dataTable as IVersionedCaptureTable)?.EnterRead();
            var records = _dataTable.Dataset.DataRecordsFrom(rowId, 1);
            return records.FirstOrDefault(record => record.RowId == rowId);
        }

        private IDataRecord FindCaptureRecord(
            ClientProcessContext processContext,
            ClientRequest request,
            out CaptureRowKey key)
        {
            return TryFindCaptureRow(processContext, request, out key) ? DataRecordFromRow(key.RowId) : null;
        }

        // Whether REQUEST's row is current, without reading it.
        private bool TryFindCaptureRow(ClientProcessContext processContext, ClientRequest request, out CaptureRowKey key)
        {
            key = request?.RowKey ?? default;
            CaptureRowLookup lookup =
                key.SourceId != Guid.Empty
                    ? _captureRows.Lookup(key)
                    : processContext == null || request == null
                        ? CaptureRowLookup.Missing
                        : _captureRows.Lookup(processContext, request.RequestNumber, out key);
            return lookup == CaptureRowLookup.Current;
        }

        private bool TryUpdateCaptureRecord(ClientProcessContext processContext, CaptureRowKey key, Action update)
        {
            if (key.SourceId == Guid.Empty)
            {
                return false;
            }
            return _captureRows.TryUpdate(processContext?.RunId ?? Guid.Empty, key, update);
        }

        private void HandleRowAdded(IDataRecord record, CaptureRowKey key, bool resolving = false)
        {
            if (record != null && record.Str(WebServiceCaptureMethod.FieldKey_DeviceName).Equals(
                    DeviceName) && _captureRows.IsCurrent(key))
            {
                ProxyConnectionModel model = ProxyConnections.AddFromDataRecord(record, false, key);
                if (resolving && model.ClientProcess.Status == ClientProcessStatus.NotRecorded)
                {
                    model.SetClientProcess(model.ClientProcess, true);
                }
            }
        }

        private void HandleRowUpdated(IDataRecord record, CaptureRowKey key)
        {
            if (record != null && record.Str(WebServiceCaptureMethod.FieldKey_DeviceName).Equals(
                    DeviceName) && _captureRows.IsCurrent(key))
            {
                ProxyConnectionModel model = ProxyConnections.UpdateFromDataRecord(key, record);
                if (model == null)
                {
                    ProxyConnections.AddFromDataRecord(record, false, key);
                }
            }
        }

        private (long RowId, CaptureRowKey Key, bool Resolving) AddCaptureRow(
            IReadOnlyDictionary<string, object> values,
            ClientProcessContext processContext,
            long requestToken)
        {
            using (_captureRows.EnterMutation())
            {
                ClientProcessInfo process = processContext?.Identity ?? ClientProcessInfo.NotRecorded;
                long rowId = _dataTable.AddRow(WebProxyCaptureSchema.Project(values, process));
                CaptureRowKey key = default;
                ClientProcessInfo catchUp = process;
                var fallback = false;
                if (processContext != null)
                {
                    try
                    {
                        if (_activeRun != Guid.Empty && _activeRun != processContext.RunId)
                        {
                            throw new InvalidOperationException("The process context belongs to another capture run.");
                        }
                        EnsureRun(processContext.RunId);
                        key = _captureRows.RegisterInserted(processContext, requestToken, rowId, process, out catchUp);
                    }
                    catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                    {
                        PublicUtilities.AppLog(
                            LogLevel.ERROR,
                            $"Client process row registration failed: {ex.GetType().Name}.");
                        key = _captureRows.RegisterFallback(processContext, requestToken, rowId, process, out catchUp);
                        fallback = true;
                        if (catchUp.Status == ClientProcessStatus.NotRecorded)
                        {
                            catchUp = new ClientProcessInfo(string.Empty, 0, null, ClientProcessStatus.Unresolved);
                        }
                    }
                }
                else
                {
                    key = _captureRows.RegisterDetached(rowId);
                }
                IDataRecord addedRecord = DataRecordFromRow(rowId);
                bool resolving = processContext != null && process.Status == ClientProcessStatus.NotRecorded;
                _uiUpdateQueue.TryEnqueue(() => HandleRowAdded(addedRecord, key, resolving));
                if (processContext != null && catchUp != process && catchUp.Status != ClientProcessStatus.NotRecorded)
                {
                    if (fallback)
                    {
                        _captureRows.ApplyFallback(key, catchUp);
                    }
                    else
                    {
                        _captureRows.Resolve(processContext, catchUp);
                    }
                }
                return (rowId, key, resolving);
            }
        }

        private void EnsureRun(Guid runId)
        {
            if (_activeRun == runId)
            {
                return;
            }
            if (_activeRun != Guid.Empty)
            {
                _captureRows.FinishRun(_activeRun);
            }
            _captureRows.StartRun(runId);
            _activeRun = runId;
        }

        private bool ApplyResolvedProcess(CaptureRowKey key, ClientProcessInfo process)
        {
            try
            {
                var applied = false;
                bool updated =
                    _captureRows.TryUpdate(
                    _activeRun,
                    key,
                    () =>
                    {
                        _dataTable.UpdateRow(key.RowId, ClientProcessRecordCodec.ToFields(process).ToArray());
                        IDataRecord record = DataRecordFromRow(key.RowId);
                        if (record != null)
                        {
                            applied = _uiUpdateQueue.TryEnqueue(() => HandleRowUpdated(record, key));
                        }
                    });
                return updated && applied;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Client process capture update failed: {ex}");
                return false;
            }
        }

        private void AdvanceSourceStamp() => Interlocked.Increment(ref _retirementEpoch);

        private bool IsRequestBlocked(ClientRequest request)
        {
            if (request == null)
                return false;

            string host = request.Host;
            string path = request.Path;

            if (string.IsNullOrEmpty(host) && !string.IsNullOrEmpty(path))
            {
                // Check if this is an absolute-form URI (e.g., GET http://example.com/path HTTP/1.1)
                if (Uri.TryCreate(path, UriKind.Absolute, out Uri absoluteUri))
                {
                    host = HostListEntry.DestinationHost(absoluteUri);
                    path = absoluteUri.PathAndQuery;
                }
                // Otherwise, assume CONNECT request where Path is the "host:port" authority
                else
                {
                    host = HostAuthority.TryParse(path, out string authorityHost, out _) ? authorityHost : path;
                    path = null;
                }
            }

            // The list model compares the host without its port (DNS spelling kept).
            return BlockList.IsBlocked(host, path);
        }

        private async Task RecheckSslConnectionsAsync(ScriptModel.Activation activation)
        {
            if (_webProxy == null)
                return;

            await _webProxy.RecheckSslConnectionsAsync(
                (connection, token) => ExecuteCapturePolicyAsync(
                    "Live SSL connection",
                    async cancellationToken =>
                    {
                        if (!activation.IsCurrent)
                            return true;

                        var parameters = new WebServiceCaptureScriptParams
                        {
                            Request = connection.Request,
                            Response = null
                        };
                        ScriptPolicyResult result = await RunScriptPolicyAsync(
                            WebServiceCaptureScriptableEventType.SslConnectionRequest,
                            parameters,
                            "Live SSL connection",
                            cancellationToken).ConfigureAwait(false);

                        // A disabled, edited, or superseded script must not disconnect
                        // a connection on the strength of a late result.
                        return !activation.IsCurrent ||
                            result == ScriptPolicyResult.FailedOpen ||
                            (result == ScriptPolicyResult.Completed && parameters.Continue);
                    },
                    token),
                activation.ApplyIfCurrent).ConfigureAwait(false);
        }

        private Task<bool> WebProxy_ReceivedSslConnectionRequestAsync(
            SslConnectionRequestEventArgs connectionEvent,
            CancellationToken requestCancellation)
        {
            return ExecuteCapturePolicyAsync(
                "SSL connection",
                async cancellationToken =>
                {
                    var scriptParameters = new WebServiceCaptureScriptParams
                    {
                        Request = connectionEvent.Request,
                        Response = null
                    };
                    ScriptPolicyResult scriptResult = await RunScriptPolicyAsync(
                        WebServiceCaptureScriptableEventType.SslConnectionRequest,
                        scriptParameters,
                        "SSL connection",
                        cancellationToken).ConfigureAwait(false);
                    if (scriptResult == ScriptPolicyResult.Aborted)
                    {
                        return false;
                    }

                    bool acceptConnection =
                        scriptResult == ScriptPolicyResult.FailedOpen ||
                        scriptParameters.Continue;
                    if (acceptConnection && IsRequestBlocked(connectionEvent.Request))
                    {
                        PublicUtilities.AppLog(LogLevel.INFO,
                            $"Blocked SSL CONNECT to '{connectionEvent.Request.Host ?? connectionEvent.Request.Path}' (BlockList)");
                        acceptConnection = false;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    string base64Body = string.Empty;
                    if (connectionEvent.Request.BodyBytes != null)
                        base64Body = Convert.ToBase64String(connectionEvent.Request.BodyBytes);

                    connectionEvent.Request.RowKey = AddCaptureRow(
                            new Dictionary<
                                string,
                                object>(
                                StringComparer.Ordinal)
                            {
                                [WebServiceCaptureMethod
                                    .FieldKey_DeviceName] =
                                    DeviceName,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestNumber] =
                                    (long)connectionEvent
                                        .Request
                                        .RequestNumber,
                                [WebServiceCaptureMethod
                                    .FieldKey_ConnectionId] =
                                    (long)connectionEvent
                                        .ConnectionID,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestTimestamp] =
                                    ProxyConnectionModel
                                        .ToDateTimeString(
                                            connectionEvent
                                                .Timestamp),
                                [WebServiceCaptureMethod
                                    .FieldKey_ResponseTimestamp] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestScheme] =
                                    connectionEvent.Request
                                        .Scheme,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestHost] =
                                    connectionEvent.Request
                                        .Host,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestPort] =
                                    connectionEvent.Request
                                        .Port,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestMethod] =
                                    connectionEvent.Request
                                        .Method,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestPath] =
                                    connectionEvent.Request
                                        .Path,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestStatus] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestLineAndHeaders] =
                                    connectionEvent.Request
                                        .FirstLineAndHeaders,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestBody] =
                                    base64Body,
                                [WebServiceCaptureMethod
                                    .FieldKey_ResponseLineAndHeaders] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_ResponseBody] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_ClientIP] =
                                    connectionEvent.ClientIP,
                                // XMAT reads a live session's headers itself, so it records no known loss.
                                [WebProxyCaptureSchema
                                    .HeadersUninspectable] =
                                    (long)HeaderProvenance.NoKnownLoss,
                            },
                            connectionEvent
                                .ProcessContext,
                            connectionEvent.Request
                                .RequestNumber).Key;
                    return acceptConnection;
                },
                requestCancellation);
        }

        private async Task<bool> ExecuteCapturePolicyAsync(
            string policyName,
            Func<CancellationToken, Task<bool>> policy,
            CancellationToken requestCancellation)
        {
            if (requestCancellation.IsCancellationRequested ||
                !_captureCallbacks.TryBegin(out var callbackLease))
            {
                return false;
            }

            using var callbackLeaseScope = callbackLease;
            CancellationToken captureCancellation =
                _captureCallbackCancellationTokenSource?.Token ??
                CancellationToken.None;
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                requestCancellation,
                captureCancellation);
            try
            {
                bool accepted = await policy(linkedCancellation.Token).ConfigureAwait(false);
                return accepted && !linkedCancellation.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"{policyName} capture policy failed: {ex}");
                return false;
            }
        }

        private async Task<ScriptPolicyResult> RunScriptPolicyAsync(
            WebServiceCaptureScriptableEventType eventType,
            WebServiceCaptureScriptParams scriptParameters,
            string scriptName,
            CancellationToken cancellationToken)
        {
            ScriptModel script = Scripts[eventType];
            if (!script.IsEnabled)
            {
                return ScriptPolicyResult.Completed;
            }
            // Never start script code after cancellation; running script code cannot be interrupted safely.
            if (cancellationToken.IsCancellationRequested)
            {
                return ScriptPolicyResult.Aborted;
            }

            using var scriptCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            scriptCancellation.CancelAfter(_scriptExecutionDeadline);
            CancellationToken scriptToken = scriptCancellation.Token;
            // Isolate synchronous user code so the transport can enforce its deadline.
            Task<WebServiceCaptureScriptParams> scriptTask = Task.Run(
                () => script.RunScriptAsync(
                    scriptParameters,
                    scriptToken));
            try
            {
                await scriptTask.WaitAsync(scriptToken).ConfigureAwait(false);
                return scriptCancellation.IsCancellationRequested
                    ? ScriptPolicyResult.Aborted
                    : ScriptPolicyResult.Completed;
            }
            catch (OperationCanceledException) when (scriptCancellation.IsCancellationRequested)
            {
                ObserveAbandonedTask(scriptTask);
                if (!cancellationToken.IsCancellationRequested)
                {
                    LogError($"{scriptName} script exceeded the {_scriptExecutionDeadline.TotalSeconds:g} second deadline.");
                }
                return ScriptPolicyResult.Aborted;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                if (scriptCancellation.IsCancellationRequested)
                {
                    return ScriptPolicyResult.Aborted;
                }

                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"{scriptName} script error {ex}");
                return ScriptPolicyResult.FailedOpen;
            }
        }

        private static void ObserveAbandonedTask(Task task)
        {
            if (task == null)
            {
                return;
            }
            _ = task.ContinueWith(
                completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously |
                    TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        private void WebProxy_CompletedSslConnectionRequest(object sender, SslConnectionCompletionEventArgs completionEvent)
        {
            if (!_captureCallbacks.TryBegin(out var callbackLease))
            {
                return;
            }

            using var callbackLeaseScope = callbackLease;
            IDataRecord record = FindCaptureRecord(
                completionEvent.ProcessContext,
                completionEvent.Request,
                out CaptureRowKey key);
            if (record == null)
            {
                return;
            }
            void Update()
            {
                _dataTable.UpdateRow(
                    record.RowId,
                    new FieldValue<string>(
                        WebServiceCaptureMethod.FieldKey_ResponseTimestamp,
                        ProxyConnectionModel.ToDateTimeString(completionEvent.Timestamp)),
                    new FieldValue<string>(WebServiceCaptureMethod.FieldKey_RequestStatus, "200"));
            }
            if (!TryUpdateCaptureRecord(completionEvent.ProcessContext, key, Update))
            {
                return;
            }
            IDataRecord updatedRecord = DataRecordFromRow(record.RowId);
            if (updatedRecord != null)
            {
                _uiUpdateQueue.TryEnqueue(() => HandleRowUpdated(updatedRecord, key));
            }
        }

        private void WebProxy_CleartextConnectEstablished(
            object sender,
            CleartextConnectEstablishedEventArgs establishedEvent)
        {
            if (!_captureCallbacks.TryBegin(
                    out var callbackLease))
            {
                return;
            }

            using var callbackLeaseScope =
                callbackLease;
            IDataRecord record =
                FindCaptureRecord(
                    establishedEvent.ProcessContext,
                    establishedEvent.Request,
                    out CaptureRowKey key);
            if (record == null)
            {
                return;
            }

            void Update()
            {
                _dataTable.UpdateRow(
                    record.RowId,
                    new FieldValue<string>(
                        WebServiceCaptureMethod
                            .FieldKey_RequestScheme,
                        Uri.UriSchemeHttp));
            }

            if (!TryUpdateCaptureRecord(
                    establishedEvent.ProcessContext,
                    key,
                    Update))
            {
                return;
            }

            IDataRecord updatedRecord =
                DataRecordFromRow(
                    record.RowId);
            if (updatedRecord != null)
            {
                _uiUpdateQueue.TryEnqueue(
                    () =>
                        HandleRowUpdated(
                            updatedRecord,
                            key));
            }
        }

        private Task<bool> WebProxy_ReceivedWebRequestAsync(
            HttpRequestEventArgs requestEvent,
            CancellationToken requestCancellation)
        {
            return ExecuteCapturePolicyAsync(
                "Web request",
                async cancellationToken =>
                {
                    var scriptParameters = new WebServiceCaptureScriptParams
                    {
                        Request = requestEvent.Request,
                        Response = null
                    };
                    ScriptPolicyResult scriptResult = await RunScriptPolicyAsync(
                        WebServiceCaptureScriptableEventType.WebRequest,
                        scriptParameters,
                        "WebRequest",
                        cancellationToken).ConfigureAwait(false);
                    if (scriptResult == ScriptPolicyResult.Aborted)
                    {
                        return false;
                    }

                    bool acceptRequest =
                        scriptResult == ScriptPolicyResult.FailedOpen ||
                        scriptParameters.Continue;
                    if (acceptRequest && IsRequestBlocked(requestEvent.Request))
                    {
                        PublicUtilities.AppLog(LogLevel.INFO,
                            $"Blocked {requestEvent.Request.Method} {requestEvent.Request.Host}{requestEvent.Request.Path} (BlockList)");
                        acceptRequest = false;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    string base64Body = string.Empty;
                    if (requestEvent.Request.BodyBytes != null)
                        base64Body = Convert.ToBase64String(requestEvent.Request.BodyBytes);

                    requestEvent.Request.RowKey = AddCaptureRow(
                            new Dictionary<
                                string,
                                object>(
                                StringComparer.Ordinal)
                            {
                                [WebServiceCaptureMethod
                                    .FieldKey_DeviceName] =
                                    DeviceName,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestNumber] =
                                    (long)requestEvent
                                        .Request
                                        .RequestNumber,
                                [WebServiceCaptureMethod
                                    .FieldKey_ConnectionId] =
                                    (long)requestEvent
                                        .ConnectionID,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestTimestamp] =
                                    ProxyConnectionModel
                                        .ToDateTimeString(
                                            requestEvent
                                                .Timestamp),
                                [WebServiceCaptureMethod
                                    .FieldKey_ResponseTimestamp] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestScheme] =
                                    requestEvent.Request
                                        .Scheme,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestHost] =
                                    requestEvent.Request
                                        .Host,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestPort] =
                                    requestEvent.Request
                                        .Port,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestMethod] =
                                    requestEvent.Request
                                        .Method,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestPath] =
                                    requestEvent.Request
                                        .Path,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestStatus] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestLineAndHeaders] =
                                    requestEvent.Request
                                        .FirstLineAndHeaders,
                                [WebServiceCaptureMethod
                                    .FieldKey_RequestBody] =
                                    base64Body,
                                [WebServiceCaptureMethod
                                    .FieldKey_ResponseLineAndHeaders] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_ResponseBody] =
                                    string.Empty,
                                [WebServiceCaptureMethod
                                    .FieldKey_ClientIP] =
                                    DeviceName,
                                // XMAT reads a live session's headers itself, so it records no known loss.
                                [WebProxyCaptureSchema
                                    .HeadersUninspectable] =
                                    (long)HeaderProvenance.NoKnownLoss,
                                // The managed replay hop that this request is, which only XMAT's own replay can open.
                                [WebProxyCaptureSchema.ManagedReplay] =
                                    requestEvent.ManagedReplay?.Provenance.ToStoredValue() ?? string.Empty,
                                [WebProxyCaptureSchema.Egress] = requestEvent.Request.Egress.ToStoredValue(),
                            },
                            requestEvent.ProcessContext,
                            requestEvent.Request
                                .RequestNumber).Key;
                    requestEvent.Request.CaptureEditValidator = edited =>
                        IsRequestBlocked(edited)
                            ? BreakpointEditDecisionStatus.TargetRefused
                            : null;
                    requestEvent.Request.BreakpointEditCommitted = evidence =>
                        ApplyBreakpointEdit(
                            requestEvent.ProcessContext,
                            requestEvent.Request.RowKey,
                            evidence);
                    return acceptRequest;
                },
                requestCancellation);
        }

        private Task<bool> WebProxy_ReceivedWebResponseAsync(
            HttpResponseEventArgs responseEvent,
            CancellationToken requestCancellation)
        {
            if (responseEvent.ResponseForwarded || responseEvent.ProxyGenerated)
            {
                return FinalizeForwardedResponseAsync(responseEvent, requestCancellation);
            }

            return ExecuteCapturePolicyAsync(
                "Web response",
                async cancellationToken =>
                {
                    var scriptParameters = new WebServiceCaptureScriptParams
                    {
                        Request = responseEvent.Request,
                        Response = responseEvent.Response
                    };
                    ScriptPolicyResult scriptResult = await RunScriptPolicyAsync(
                        WebServiceCaptureScriptableEventType.WebResponse,
                        scriptParameters,
                        "WebResponse",
                        cancellationToken).ConfigureAwait(false);
                    if (scriptResult == ScriptPolicyResult.Aborted)
                    {
                        return false;
                    }

                    bool sendResponse =
                        scriptResult == ScriptPolicyResult.FailedOpen ||
                        scriptParameters.Continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!responseEvent.DeferCaptureUntilWrite) UpdateResponseRow(responseEvent, ended: true);
                    return sendResponse;
                },
                requestCancellation);
        }

        // A streamed response has already reached the client, and the proxy reports its end once, also while the capture
        // stops. Its row is completed first, with the body that the capture kept and the time the stream ended, whatever
        // the cancellation: only the WebResponse script that runs afterwards on a copy can be cut short. A response that
        // XMAT itself sent instead of the server's (a 502 or 504, say) is recorded the same way, but no script runs for it.
        private async Task<bool> FinalizeForwardedResponseAsync(
            HttpResponseEventArgs responseEvent,
            CancellationToken finalizationCancellation)
        {
            if (!_captureCallbacks.TryBegin(out var callbackLease))
            {
                return false;
            }

            using var callbackLeaseScope = callbackLease;
            try
            {
                UpdateResponseRow(responseEvent, ended: true);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Recording a forwarded response failed: {ex}");
            }
            if (responseEvent.ProxyGenerated)
            {
                return true;
            }

            CancellationToken captureCancellation =
                _captureCallbackCancellationTokenSource?.Token ??
                CancellationToken.None;
            using var scriptCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                finalizationCancellation,
                captureCancellation);
            try
            {
                await RunForwardedResponseScriptAsync(responseEvent, scriptCancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"WebResponse script for a streamed response failed: {ex}");
            }
            return true;
        }

        // A streamed response's row shows its status and headers once they were forwarded, then the body that the capture
        // kept when it reached the capture limit. Its script runs, and its response time is recorded, only when the body
        // ends: until then a live export skips the row as incomplete instead of failing when the row changes again.
        private Task WebProxy_WebResponseProgressAsync(
            HttpResponseEventArgs responseEvent,
            CancellationToken requestCancellation)
        {
            return ExecuteCapturePolicyAsync(
                "Web response progress",
                cancellationToken =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    UpdateResponseRow(responseEvent, ended: false);
                    return Task.FromResult(true);
                },
                requestCancellation);
        }

        // The client already has a streamed response, so its script runs on a copy (as in Fiddler) that holds the body the
        // capture kept. A change that the script made, or Continue = false, is logged as ignored; a timeout is logged by
        // RunScriptPolicyAsync.
        private async Task RunForwardedResponseScriptAsync(
            HttpResponseEventArgs responseEvent,
            CancellationToken cancellationToken)
        {
            if (!Scripts[WebServiceCaptureScriptableEventType.WebResponse].IsEnabled)
            {
                return;
            }

            ServerResponse forwarded = responseEvent.Response;
            ServerResponse copy = CopyResponse(forwarded);
            var scriptParameters = new WebServiceCaptureScriptParams
            {
                Request = responseEvent.Request,
                Response = copy
            };
            await RunScriptPolicyAsync(
                WebServiceCaptureScriptableEventType.WebResponse,
                scriptParameters,
                "WebResponse",
                cancellationToken).ConfigureAwait(false);
            if (!scriptParameters.Continue ||
                !ReferenceEquals(scriptParameters.Response, copy) ||
                copy.FirstLineAndHeaders != forwarded.FirstLineAndHeaders ||
                copy.BodyBytes == null ||
                !copy.BodyBytes.AsSpan().SequenceEqual(forwarded.BodyBytes))
            {
                ClientRequest request = responseEvent.Request;
                LogWarning(
                    "WebResponse script changes do not apply to streamed responses: the response to " +
                    $"{request?.Method} {request?.Host}{request?.Path} was already forwarded to the client.");
            }
        }

        private static ServerResponse CopyResponse(ServerResponse response)
        {
            var copy = new ServerResponse
            {
                RequestNumber = response.RequestNumber,
                Version = response.Version,
                StreamId = response.StreamId,
                Status = response.Status,
                StatusDescription = response.StatusDescription,
                BodyBytes = (byte[])response.BodyBytes?.Clone() ?? Array.Empty<byte>(),
                CaptureTruncatedAt = response.CaptureTruncatedAt,
            };
            CopyHeaders(response.Headers, copy.Headers);
            CopyHeaders(response.ContentHeaders, copy.ContentHeaders);
            CopyHeaders(response.Trailers, copy.Trailers);
            return copy;
        }

        private static void CopyHeaders(HeaderCollection source, HeaderCollection target)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> header in
                (IEnumerable<KeyValuePair<string, IEnumerable<string>>>)source)
            {
                foreach (string value in header.Value)
                {
                    target.Add(header.Key, value);
                }
            }
        }

        private void ApplyBreakpointEdit(
            ClientProcessContext processContext,
            CaptureRowKey key,
            BreakpointEditEvidence evidence)
        {
            if (evidence.Stage != BreakpointStage.Request)
            {
                return;
            }
            var fields = new List<IFieldValue>();
            AddFields(
                fields,
                BreakpointEditCaptureProjection.RequestFields(evidence));
            AddFields(
                fields,
                BreakpointEditCaptureProjection.EvidenceFields(evidence));
            if (!TryUpdateCaptureRecord(
                    processContext,
                    key,
                    () => _dataTable.UpdateRow(key.RowId, fields.ToArray())))
            {
                return;
            }
            IDataRecord updated = DataRecordFromRow(key.RowId);
            if (updated != null)
            {
                _uiUpdateQueue.TryEnqueue(() => HandleRowUpdated(updated, key));
            }
        }

        private static void AddFields(
            ICollection<IFieldValue> fields,
            IReadOnlyDictionary<string, string> values)
        {
            foreach (KeyValuePair<string, string> value in values)
            {
                fields.Add(new FieldValue<string>(value.Key, value.Value));
            }
        }

        // Records the response as the client received it in its request's row; ENDED records its response time too. A body
        // array that the row already holds is not stored (or encoded) again: the proxy publishes a streamed response's
        // captured prefix once and never changes it. The row is not read before it is updated, since it may hold that
        // prefix already.
        private void UpdateResponseRow(HttpResponseEventArgs responseEvent, bool ended)
        {
            ServerResponse response = responseEvent.Response;
            if (!TryFindCaptureRow(responseEvent.ProcessContext, responseEvent.Request, out CaptureRowKey key))
            {
                return;
            }

            byte[] body = response.BodyBytes ?? Array.Empty<byte>();
            BreakpointEditEvidence editEvidence = responseEvent.Request.BreakpointEditEvidence;
            ResponseIntervention intervention =
                BreakpointEditCaptureProjection.InterventionFor(
                    editEvidence,
                    responseEvent.CaptureIntervention);
            var fields = new List<IFieldValue>
            {
                new FieldValue<string>(WebServiceCaptureMethod.FieldKey_RequestStatus, response.Status),
                new FieldValue<string>(
                    WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders,
                    response.FirstLineAndHeaders),
                new FieldValue<string>(WebProxyCaptureSchema.ResponseTrailers, response.Trailers.ToString()),
                new FieldValue<long>(WebProxyCaptureSchema.ResponseBodyTruncatedAt, response.CaptureTruncatedAt),
                new FieldValue<string>(
                    WebProxyCaptureSchema.ResponseInterventionField,
                    intervention.ToStoredValue()),
            };
            if (editEvidence != null)
            {
                AddFields(
                    fields,
                    BreakpointEditCaptureProjection.EvidenceFields(editEvidence));
            }
            if (!_storedResponseBodies.TryGetValue(response, out byte[] stored) || !ReferenceEquals(stored, body))
            {
                fields.Add(new FieldValue<string>(
                    WebServiceCaptureMethod.FieldKey_ResponseBody,
                    Convert.ToBase64String(body)));
            }
            if (ended)
            {
                fields.Add(new FieldValue<string>(
                    WebServiceCaptureMethod.FieldKey_ResponseTimestamp,
                    ProxyConnectionModel.ToDateTimeString(responseEvent.Timestamp)));
            }
            if (TryUpdateCaptureRecord(
                    responseEvent.ProcessContext,
                    key,
                    () => _dataTable.UpdateRow(key.RowId, fields.ToArray())))
            {
                _storedResponseBodies.AddOrUpdate(response, body);
                IDataRecord updatedRecord = DataRecordFromRow(key.RowId);
                if (updatedRecord != null)
                {
                    _uiUpdateQueue.TryEnqueue(() => HandleRowUpdated(updatedRecord, key));
                }
            }
        }

        private bool UpdateRequestInterventionRow(RequestInterventionEventArgs intervention)
        {
            if (!TryFindCaptureRow(intervention.ProcessContext, intervention.Request, out CaptureRowKey key))
            {
                LogWarning("Why XMAT ended a request could not be recorded because its captured request row is missing.");
                return false;
            }
            string value = intervention.Intervention.ToStoredValue();
            if (string.IsNullOrEmpty(value))
            {
                LogWarning("Why XMAT ended a request could not be recorded because the reason is invalid.");
                return false;
            }
            if (!TryUpdateCaptureRecord(
                    intervention.ProcessContext,
                    key,
                    () => _dataTable.UpdateRow(
                        key.RowId,
                        new FieldValue<string>(WebProxyCaptureSchema.ResponseInterventionField, value))))
            {
                LogWarning("Why XMAT ended a request could not be recorded in the capture.");
                return false;
            }
            IDataRecord updatedRecord = DataRecordFromRow(key.RowId);
            if (updatedRecord != null)
                _uiUpdateQueue.TryEnqueue(() => HandleRowUpdated(updatedRecord, key));
            return true;
        }

        private bool UpdateRequestEgressRow(RequestEgressEventArgs egress)
        {
            if (!TryFindCaptureRow(egress.ProcessContext, egress.Request, out CaptureRowKey key))
            {
                LogWarning("Request egress could not be recorded because its captured request row is missing.");
                return false;
            }
            string value = egress.Egress.ToStoredValue();
            if (string.IsNullOrEmpty(value) ||
                !TryUpdateCaptureRecord(
                    egress.ProcessContext,
                    key,
                    () => _dataTable.UpdateRow(key.RowId, new FieldValue<string>(WebProxyCaptureSchema.Egress, value))))
            {
                LogWarning("Request egress could not be recorded in the capture.");
                return false;
            }
            _uiUpdateQueue.TryEnqueue(() => ApplyRequestEgressToUi(key, egress.Egress));
            return true;
        }

        private void ApplyRequestEgressToUi(CaptureRowKey key, EgressProvenance provenance)
        {
            if (!_captureRows.IsCurrent(key))
            {
                return;
            }
            ProxyConnections.ByKey(key)?.SetEgress(provenance);
        }

        private void LogWarning(string message)
        {
            PublicUtilities.AppLog(LogLevel.WARN, message);
            LogObserver?.Invoke(LogLevel.WARN, message);
        }

        private void LogError(string message)
        {
            PublicUtilities.AppLog(LogLevel.ERROR, message);
            LogObserver?.Invoke(LogLevel.ERROR, message);
        }

        private void WebProxy_WebSocketMessage(object sender, WebSocketMessageEventArgs messageEvent)
        {
            if (!_captureCallbacks.TryBegin(out var callbackLease))
            {
                return;
            }

            using var callbackLeaseScope = callbackLease;
            if (messageEvent.RowKey.SourceId != Guid.Empty)
            {
                CaptureRowLookup lookup = _captureRows.Lookup(messageEvent.RowKey);
                CaptureRowKey current = default;
                if (lookup == CaptureRowLookup.Retired)
                {
                    return;
                }
                if (lookup == CaptureRowLookup.Missing &&
                    (messageEvent.ProcessContext == null ||
                        !_captureRows.TryGetOrCreateStream(
                            messageEvent.ProcessContext,
                            messageEvent.RequestNumber,
                            out current)))
                {
                    return;
                }
                if (lookup == CaptureRowLookup.Missing)
                {
                    messageEvent.RowKey = current;
                }
            }
            else if (messageEvent.ProcessContext != null)
            {
                if (!_captureRows.TryGetOrCreateStream(
                        messageEvent.ProcessContext,
                        messageEvent.RequestNumber,
                        out CaptureRowKey key))
                {
                    return;
                }
                messageEvent.RowKey = key;
            }
            _uiUpdateQueue.TryEnqueue(() =>
            {
                if (messageEvent.RowKey.SourceId != Guid.Empty && !_captureRows.IsCurrent(messageEvent.RowKey))
                {
                    return;
                }
                var message = new WebSocketMessageModel(messageEvent);
                WebSocketMessages.AddMessage(message);
                SelectedWebSocketMessage = message;
            });
        }

        private void WebProxy_WebSocketClosed(object sender, WebSocketClosedEventArgs messageEvent)
        {
            _ = sender;
            if (messageEvent.ProcessContext != null)
            {
                _captureRows.CloseStream(messageEvent.ProcessContext, messageEvent.RequestNumber);
            }
        }

        private void WebProxy_ConnectionClosed(object sender, ConnectionClosedEventArgs connectionEvent)
        {
            _ = sender;
            if (connectionEvent.ProcessContext != null)
            {
                _captureRows.CloseConnection(connectionEvent.ProcessContext);
            }
        }

        public void ClearAllCaptures()
        {
            using (_captureRows.EnterMutation())
            {
                _captureRows.AdvanceGeneration();
                AdvanceSourceStamp();
                ClearCaptureViewModels();
                if (_captureDataSource == CaptureDataSource.ActiveTable)
                {
                    _dataTable?.RemoveRowsWhere(
                        new FieldValue<string>(WebServiceCaptureMethod.FieldKey_DeviceName, DeviceName));
                }
                _loadedCaptureDataset = null;
                ReplaceShapingHistory(null);
            }
        }

        internal void PrepareForActiveCaptureData()
        {
            _captureRows.AdvanceGeneration();
            AdvanceSourceStamp();
            _captureDataSource = CaptureDataSource.ActiveTable;
            _loadedCaptureDataset = null;
        }

        private void ClearCaptureViewModels()
        {
            ProxyConnections.RemoveAll();
            SelectedConnectionModel = null;
            WebSocketMessages.Clear();
            SelectedWebSocketMessage = null;
        }

        public void ImportFromFiddler(string fromFilePath)
        {
            using (var cancelTokenSource = new CancellationTokenSource())
            {
                _fiddlerAsyncImportCancelTokenSource = cancelTokenSource;
                _importResetEvent.Reset();
                try
                {
                    var cancelToken = _fiddlerAsyncImportCancelTokenSource.Token;

                    // convert what we can from a Fiddler file into a bunch of
                    // proxy connection models...
                    FiddlerSazImportResult imported = FiddlerSazHandler.ImportSazFileWithDiagnostics(fromFilePath, cancelToken);
                    EnsureRoomForImportedShaping(imported.Shaping);
                    ProxyConnections = imported.Records;
                    ReplaceShapingHistory(imported.Shaping);

                    // ...and then do the actual adding to the table
                    ImportCapturesToTable(
                        DeviceName,
                        _dataTable,
                        cancelToken);

                    // update the 3 filter sets
                    var list = (from p in ProxyConnections select p.Host).Distinct().ToList();
                    HostFilterList = UpdateFilter(list);
                    list = (from p in ProxyConnections select p.Status).Distinct().ToList();
                    StatusFilterList = UpdateFilter(list);
                    list = (from p in ProxyConnections select p.Method).Distinct().ToList();
                    MethodFilterList = UpdateFilter(list);
                }
                catch (OperationCanceledException)
                {
                    // we do not need to do anything...
                }
                finally
                {
                    lock (_lockObj)
                    {
                        _fiddlerAsyncImportCancelTokenSource = null;
                    }
                    _importResetEvent.Set();
                }
            }
        }

        public ObservableCollection<CheckedListItem> UpdateFilter(IList<string> list)
        {
            var cli = list.Select(l => new CheckedListItem() { IsChecked = true, Text = l });
            return new ObservableCollection<CheckedListItem>(cli.ToList());
        }

        public void CancelExistingFiddlerImport()
        {
            lock (_lockObj)
            {
                if (_fiddlerAsyncImportCancelTokenSource != null)
                {
                    _fiddlerAsyncImportCancelTokenSource.Cancel();
                }
            }

            // we usually want to do some cleanup, or another import, right away
            // so we will wait until the cancellation completes
            _importResetEvent.WaitOne();
        }

        private ManualResetEvent _importResetEvent = new ManualResetEvent(true);
        private CancellationTokenSource _fiddlerAsyncImportCancelTokenSource;
        private bool _isRunning;
        private ControllerParameters _parameters;

        private sealed class TransitionLease : IDisposable
        {
            private WebServiceDeviceCaptureController _owner;

            internal TransitionLease(WebServiceDeviceCaptureController owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                var owner = _owner;
                _owner = null;
                if (owner != null)
                {
                    owner.IsTransitioning = false;
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        public void RaisePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        private void NotifyPropertyChangesSafely(
            params string[] propertyNames)
        {
            Delegate[] subscribers =
                PropertyChanged?.GetInvocationList();
            if (subscribers == null)
            {
                return;
            }
            foreach (string propertyName in propertyNames)
            {
                var args =
                    new PropertyChangedEventArgs(
                        propertyName);
                foreach (Delegate subscriber in subscribers)
                {
                    try
                    {
                        ((PropertyChangedEventHandler)subscriber)(
                            this,
                            args);
                    }
                    catch (Exception exception) when (
                        !ExceptionUtilities.IsFatal(
                            exception))
                    {
                        PublicUtilities.AppLog(
                            LogLevel.ERROR,
                            $"Capture reload notification failed: {exception}");
                    }
                }
            }
        }
    }
}
