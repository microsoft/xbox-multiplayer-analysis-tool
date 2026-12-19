// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using XMAT.AgentConnection;
using XMAT.ApplicationServices;
using XMAT.Models;
using XMAT.Operations.AutoResponder;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;

namespace XMAT.AgentAccess
{
    internal sealed class AgentAccessHost : IAsyncDisposable
    {
        private const int MaximumConnections = 8;
        private readonly object _gate = new();
        private readonly CaptureAppModel _model;
        private readonly Dictionary<Guid, Connection> _connections = new();
        private readonly CaptureCatalog _catalog;
        private readonly AgentCaptureApplication _application;
        private readonly AgentQueryApplication _queries;
        private readonly AgentDataApplication _data;
        private readonly AgentScriptApplication _scripts;
        private readonly AgentDeviceApplication _devices;
        private readonly AgentProxyApplication _proxy;
        private readonly AgentGatewayApplication _gateway;
        private readonly AgentCaptureFileApplication _captureFiles;
        private readonly AgentClearApplication _clear;
        private readonly AgentAdministrationApplication _administration;
        private readonly AgentHostApplication _lifecycle;
        private readonly ICaptureQueries _captureQueries;
        private readonly AgentAccessPolicyService _policy;
        private readonly SemaphoreSlim _policyChanges = new(1, 1);
        private CancellationTokenSource _listening;
        private Task _accepting = Task.CompletedTask;
        private Task _stopping;
        private volatile bool _ready;
        private volatile bool _disposed;
        private volatile bool _paused;

        internal Guid InstanceId { get; }
        internal AgentRuntime Runtime { get; }
        internal AgentAccessPolicyService Policy => _policy;
        internal bool IsEnabled => Runtime.IsEnabled;
        internal bool IsAccepting => IsEnabled && !_paused && !_disposed;
        internal event EventHandler Changed;

        // M2 classification cannot survive connection cleanup.
        internal bool HasReplyClassification(AgentSession session) => _data.HasReplyClassification(session);

        // Test seams: initialLimits, summaryInputs, timeProvider, routeObserver, and replayPreview.
        // Production uses default limits, model inputs/routes, the system clock, and a new preview operation.
        internal AgentAccessHost(
            CaptureAppModel model,
            Dispatcher dispatcher,
            ICaptureOperations operations = null,
            ICaptureDevices devices = null,
            ICaptureProxyOperations proxyOperations = null,
            ICaptureGatewayOperations gatewayOperations = null,
            ICaptureEtlImports etlImports = null,
            AgentAccessPolicyService policy = null,
            Guid? instanceId = null,
            AgentLimits initialLimits = null,
            ICaptureFileInputs summaryInputs = null,
            TimeProvider timeProvider = null,
            IManagedReplayRouteObserver routeObserver = null,
            ReplayOperation replayPreview = null)
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(dispatcher);
            _policy = policy;
            InstanceId = instanceId ?? Guid.NewGuid();
            if (InstanceId == Guid.Empty)
                throw new ArgumentOutOfRangeException(nameof(instanceId));
            Runtime = new(policy, initialLimits: initialLimits);
            _model = model;
            _catalog = model.CaptureCatalog;
            _application = new AgentCaptureApplication(Runtime, _catalog, operations ?? model.CaptureOperations,
                () => IsAccepting, model.CaptureRecoveryOperations, model.CaptureDataOperations);
            _captureQueries = model.CaptureQueries;
            _queries = new AgentQueryApplication(Runtime, _captureQueries, () => IsAccepting, model.CaptureFileExports);
            _data = new AgentDataApplication(Runtime, model.CaptureInvestigation, () => IsAccepting,
                model.CaptureFileExports, model, summaryInputs ?? model.CaptureFileInputs, timeProvider,
                routeObserver ?? new ManagedReplayRouteObserver(model, dispatcher), replayPreview);
            _scripts = new AgentScriptApplication(Runtime, model.CaptureScripts, () => IsAccepting,
                model.CaptureFileExports, model.CaptureFileInputs);
            _devices = new AgentDeviceApplication(Runtime, devices ?? model.CaptureDevices, _catalog, () => IsAccepting);
            _proxy = new AgentProxyApplication(Runtime, _catalog, proxyOperations ?? model.CaptureProxyOperations,
                _application, () => IsAccepting);
            _gateway = new AgentGatewayApplication(
                Runtime,
                _catalog,
                gatewayOperations ?? model.CaptureGatewayOperations,
                () => IsAccepting);
            _captureFiles = new AgentCaptureFileApplication(Runtime, model.CaptureQueries, model.CaptureFiles,
                model.CaptureFileExports, () => IsAccepting, model.CaptureFileInputs, model.CaptureFileLoads,
                model.CaptureSazImports, model.CaptureHarImports, etlImports ?? model.CaptureEtlImports,
                model.CaptureReadonlySources);
            _clear = new AgentClearApplication(Runtime, _catalog, model.CaptureDataOperations, () => IsAccepting);
            _administration = new AgentAdministrationApplication(Runtime, model.HostPolicyOperations,
                model.ApplicationPreferences, model.ApplicationDiagnostics, model.DesktopActions,
                () => IsAccepting, model.CaptureFileExports);
            _lifecycle = new(Runtime, model.HostLifecycle, PauseRequests, ResumeRequests);
            Runtime.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            model.PropertyChanged += ModelPropertyChanged;
            model.CaptureDeviceContexts.CollectionChanged += DeviceContextsChanged;
            if (policy != null)
                policy.Changed += OnPolicyChanged;
        }

        private void DeviceContextsChanged(object sender, NotifyCollectionChangedEventArgs args) =>
            Changed?.Invoke(this, EventArgs.Empty);

        private void ModelPropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(CaptureAppModel.ActiveDatabase) or nameof(CaptureAppModel.LoadedDatabase))
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        internal void MarkReady()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_ready)
                return;
            _ready = true;
            if (_policy != null)
            {
                _policy.StartWatching();
                _ = SynchronizePolicyAndReportFailureAsync();
            }
        }
        internal void PauseRequests() => _paused = true;
        internal void ResumeRequests()
        {
            _paused = false;
            if (_policy != null && !_disposed)
                _ = SynchronizePolicyAndReportFailureAsync();
        }

        private void OnPolicyChanged(object sender, EventArgs args) =>
            _ = SynchronizePolicyAndReportFailureAsync();

        private async Task SynchronizePolicyAndReportFailureAsync()
        {
            try
            { await SynchronizePolicyAsync(); }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                Trace.TraceError("The XMAT agent host could not apply its saved policy.");
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        internal async Task SynchronizePolicyAsync()
        {
            if (_policy == null)
                return;
            await _policyChanges.WaitAsync();
            try
            {
                if (!_ready || _disposed)
                    return;
                await Runtime.ApplyPolicyAsync();
                if (!_policy.Current.Settings.Enabled)
                {
                    await DisableAsync();
                    return;
                }
                Task stopping;
                lock (_gate)
                { stopping = _stopping; }
                if (stopping != null)
                    await stopping;
                if (!_paused && !_disposed && _policy.Current.Settings.Enabled)
                    Enable();
            }
            finally { _policyChanges.Release(); }
        }
        internal Task<IReadOnlyList<CaptureDescriptor>> GetCapturesAsync() => _catalog.GetCapturesAsync();
        internal Task<IReadOnlyList<QuerySourceDescriptor>> GetSourcesAsync() => _model.GetInvestigationSourcesAsync();
        internal IReadOnlyList<ExportFolderDescriptor> GetExportFolders() => _model.CaptureFileExports.GetFolders();
        internal Task<ExportFolderDescriptor> RegisterExportFolderAsync(string path) =>
            _model.CaptureFileExports.RegisterFolderAsync(path);
        internal IReadOnlyList<InputFileDescriptor> GetInputFiles() => _model.CaptureFileInputs.GetInputs();
        internal async Task<InputFileDescriptor> RegisterInputFileAsync(string path, long maximumBytes = 512L * 1024 * 1024)
        {
            var input = await _model.CaptureFileInputs.RegisterAsync(path, maximumBytes);
            Changed?.Invoke(this, EventArgs.Empty);
            return input;
        }
        internal async Task<InputFileDescriptor> RegisterAutoResponderRuleFileAsync(
            string path, CaptureInputKind expectedKind, long maximumBytes = AutoResponderRuleFileReader.MaximumFileBytes)
        {
            var input = await _model.CaptureFileInputs.RegisterAutoResponderRuleFileAsync(
                path, expectedKind, maximumBytes);
            Changed?.Invoke(this, EventArgs.Empty);
            return input;
        }

        internal void Enable()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_ready || _paused || _stopping is { IsCompletedSuccessfully: false })
                {
                    throw new AgentAccessException(AgentAccessError.OperationUnavailable);
                }
                if (IsEnabled)
                {
                    return;
                }
                _stopping = null;
                _listening = new CancellationTokenSource();
                var pipe = CreatePipe();
                Runtime.Enable();
                _accepting = AcceptAsync(pipe, _listening.Token);
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        internal Task DisableAsync()
        {
            TaskCompletionSource completion;
            CancellationTokenSource listening;
            Task accepting;
            Connection[] connections;
            bool wasPaused;
            lock (_gate)
            {
                if (_stopping != null && !_stopping.IsFaulted && !_stopping.IsCanceled)
                {
                    return _stopping;
                }
                wasPaused = _paused;
                _paused = true;
                listening = _listening;
                accepting = _accepting;
                connections = _connections.Values.ToArray();
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _stopping = completion.Task;
            }
            _ = StopCoreAsync(listening, accepting, connections, wasPaused, completion);
            return completion.Task;
        }

        private async Task StopCoreAsync(
            CancellationTokenSource listening,
            Task accepting,
            Connection[] connections,
            bool wasPaused,
            TaskCompletionSource completion)
        {
            try
            {
                var draining = Runtime.DisableAsync();
                if (listening != null)
                {
                    await listening.CancelAsync();
                }
                foreach (var connection in connections)
                {
                    await CancelConnectionAsync(connection);
                }
                await accepting;
                // Include connections accepted immediately before listening was cancelled.
                lock (_gate)
                { connections = _connections.Values.ToArray(); }
                foreach (var connection in connections)
                {
                    await CancelConnectionAsync(connection);
                }
                await draining;
                await Task.WhenAll(connections.Select(connection => connection.Worker));
                await FinishCleanupAsync(_queries.DisposeResultsAsync);
                await FinishCleanupAsync(_data.DisposeResultsAsync);
                await FinishCleanupAsync(_scripts.DisposeResultsAsync);
                await FinishCleanupAsync(_administration.DrainAsync);
                await Runtime.RetryTemporaryCleanupAsync();
                listening?.Dispose();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
            finally
            {
                _paused = wasPaused;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        private static async Task FinishCleanupAsync(Func<Task> cleanup)
        {
            try
            { await cleanup(); }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                PublicUtilities.AppLog(LogLevel.ERROR,
                    $"Agent temporary cleanup could not finish ({exception.GetType().FullName}).");
            }
        }

        internal AgentSession FindSession(Guid id)
        {
            lock (_gate)
            {
                return _connections.TryGetValue(id, out var connection) ? connection.Session :
                    throw new AgentAccessException(AgentAccessError.SessionClosed);
            }
        }

        internal async Task RevokeAsync(Guid id)
        {
            Connection connection;
            lock (_gate)
            {
                connection = _connections.TryGetValue(id, out var found) ? found :
                    throw new AgentAccessException(AgentAccessError.SessionClosed);
            }
            var ending = Runtime.EndSessionAsync(connection.Session, revoked: true);
            await CancelConnectionAsync(connection);
            await ending;
        }

        internal string ConnectionConfiguration
        {
            get => AgentClientConfiguration.Create(AppContext.BaseDirectory, AgentClientKind.Copilot,
                instance: AgentInstanceRecord.ForCurrentProcess(InstanceId,
                    _model.IsHeadless ? "headless" : "desktop", _ready ? "ready" : "starting", IsEnabled)).Configuration;
        }

        private NamedPipeServerStream CreatePipe() => AgentLocalPipe.Create(InstanceId, MaximumConnections + 1);

        private async Task AcceptAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(cancellationToken);
                    lock (_gate)
                    {
                        if (_connections.Count >= MaximumConnections || !IsAccepting || !AgentLocalPipe.IsAllowedClient(pipe))
                        {
                            pipe.Dispose();
                        }
                        else
                        {
                            Runtime.TrimDisconnectedHistory();
                            var session = Runtime.Connect("MCP client");
                            var connection = new Connection(session,
                                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
                            _connections.Add(session.Id, connection);
                            var connected = pipe;
                            connection.Worker = Task.Run(() => ServeAsync(connection, connected), CancellationToken.None);
                        }
                    }
                    pipe = CreatePipe();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                Trace.TraceError("The XMAT agent listener stopped.");
                _ = Task.Run(() => DisableAsync(), CancellationToken.None);
            }
            finally { pipe.Dispose(); }
        }

        private async Task ServeAsync(Connection connection, NamedPipeServerStream pipe)
        {
            try
            {
                // Open classification before serving; only this connection's cleanup retires it.
                _data.OpenReplyClassification(connection.Session);
                await using var bounded = new BoundedMcpInputStream(pipe);
                McpServer server = null;
                var tools = new AgentMcpTools(Runtime, connection.Session, _application, _queries, _data, _scripts, _devices, _proxy, _gateway, _captureFiles, _clear, _administration,
                    () => server?.ClientInfo?.Name ?? "MCP client", _lifecycle, _model.IsHeadless, () => CloseConnection(connection));
                server = McpServer.Create(new StreamServerTransport(bounded, pipe), new McpServerOptions
                {
                    ServerInfo = new Implementation { Name = "XMAT", Version = "0.3.0" },
                    ServerInstructions = Localization.GetLocalizedString("AGENT_SERVER_INSTRUCTIONS",
                        _model.IsHeadless ? "headless" : "desktop", System.IO.Path.Combine(AppContext.BaseDirectory, "AGENTS.md")),
                    ToolCollection = tools.Create()
                });
                await using (server)
                {
                    await server.RunAsync(connection.Cancellation.Token);
                }
            }
            catch (OperationCanceledException) when (connection.Cancellation.IsCancellationRequested) { }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                Trace.TraceError("An XMAT agent connection ended.");
            }
            finally
            {
                pipe.Dispose();
                try
                {
                    await Runtime.EndSessionAsync(connection.Session);
                }
                catch (AgentAccessException exception) when (exception.Error == AgentAccessError.SessionClosed) { }
                finally
                {
                    // Retire classification before late work can publish another reply.
                    _data.ForgetReplyClassification(connection.Session);
                    lock (_gate)
                    { _connections.Remove(connection.Session.Id); }
                    connection.Cancellation.Dispose();
                }
            }
        }

        private static async Task CancelConnectionAsync(Connection connection)
        {
            try
            { await connection.Cancellation.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        // Cancel server and transport before a closing request can write again.
        private static void CloseConnection(Connection connection)
        {
            try
            { connection.Cancellation.Cancel(); }
            catch (ObjectDisposedException)
            {
                // Cleanup already disposed the connection's cancellation, so it is closed.
            }
            catch (AggregateException)
            {
                Trace.TraceError("An XMAT agent connection did not close cleanly.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            _disposed = true;
            if (_policy != null)
                _policy.Changed -= OnPolicyChanged;
            _model.PropertyChanged -= ModelPropertyChanged;
            _model.CaptureDeviceContexts.CollectionChanged -= DeviceContextsChanged;
            await DisableAsync();
            await _policyChanges.WaitAsync();
            _policyChanges.Release();
            await _administration.DisposeAsync();
            await _lifecycle.DisposeAsync();
            await Runtime.DisposeAsync();
        }

        private sealed class Connection(AgentSession session, CancellationTokenSource cancellation)
        {
            internal AgentSession Session { get; } = session;
            internal CancellationTokenSource Cancellation { get; } = cancellation;
            internal Task Worker { get; set; } = Task.CompletedTask;
        }
    }
}
