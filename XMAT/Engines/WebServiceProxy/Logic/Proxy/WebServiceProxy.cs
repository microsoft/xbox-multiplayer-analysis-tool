// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture.Proxy
{
    public sealed class WebServiceProxyOptions
    {
        internal WebServiceProxyOptions(CaptureGatewayConfiguration gatewayConfiguration)
        {
            GatewayConfiguration = gatewayConfiguration ??
                throw new ArgumentNullException(nameof(gatewayConfiguration));
        }

        public int Port { get; set; }
        public string LogFilePath { get; set; }
        public LogLevel CurrentLogLevel { get; set; }
        public NetworkShapingController Shaping { get; set; }
        public int BodyTimeoutSeconds { get; set; }
        public IPAddress ListenAddress { get; set; }
        public bool DisableHttp3 { get; set; }
        internal CaptureGatewayConfiguration GatewayConfiguration { get; }
        internal IGatewayCredentialStore GatewayCredentialStore { get; set; }
        internal IReadOnlyList<int> KnownLocalListenerPorts { get; set; }
        internal BreakpointCoordinator RequestBreakpoints { get; set; }
        internal CancellationToken BreakpointCaptureEnding { get; set; }
        internal Guid RunId { get; set; }
        internal Action BreakpointRunStarting { get; set; }
    }

    internal class WebServiceProxy : IWebServiceProxy
    {
        public event EventHandler<InitialConnectionEventArgs> ReceivedInitialConnection;
        public event EventHandler<SslConnectionRequestEventArgs> ReceivedSslConnectionRequest;
        public event EventHandler<SslConnectionCompletionEventArgs> CompletedSslConnectionRequest;
        public event EventHandler<ConnectionFailureEventArgs> FailedSslConnectionRequest;
        internal event EventHandler<CleartextConnectEstablishedEventArgs>
            CleartextConnectEstablished;
        public event EventHandler<HttpRequestEventArgs> ReceivedWebRequest;
        public event EventHandler<HttpResponseEventArgs> ReceivedWebResponse;
        internal event EventHandler<RequestInterventionEventArgs> RequestIntervention;
        internal event EventHandler<RequestEgressEventArgs> RequestEgressSelected;
        internal event EventHandler<RequestEgressEventArgs> RequestEgressCorrected;
        internal event EventHandler<HttpResponseEventArgs> BufferedOriginResponseWritten;
        public event EventHandler<WebSocketOpenedEventArgs> WebSocketOpened;
        public event EventHandler<WebSocketMessageEventArgs> WebSocketMessage;
        public event EventHandler<WebSocketClosedEventArgs> WebSocketClosed;
        public event EventHandler<ConnectionClosedEventArgs> ConnectionClosed;
        public event EventHandler ProxyStopped;

        public bool IsProxyEnabled { get { return State == ProxyState.Running; } }
        public Func<SslConnectionRequestEventArgs, CancellationToken, Task<bool>> SslConnectionRequestPolicyAsync { get; set; }
        public Func<HttpRequestEventArgs, CancellationToken, Task<bool>> WebRequestPolicyAsync { get; set; }
        public Func<HttpResponseEventArgs, CancellationToken, Task<bool>> WebResponsePolicyAsync { get; set; }

        // Capture-only notice for streamed responses: raised when their headers have been sent and
        // when the captured body reaches the capture limit, before the response ends. It cannot
        // change or block the response; WebResponsePolicyAsync still runs once the body ends.
        internal Func<HttpResponseEventArgs, CancellationToken, Task> WebResponseProgressAsync { get; set; }

        // This proxy's streaming options; null follows the preferences (ResponseStreamingOptions.Current).
        internal ResponseStreamingOptions ResponseStreaming { get; set; }

        internal ResponseStreamingOptions EffectiveResponseStreaming =>
            ResponseStreaming ?? ResponseStreamingOptions.Current;

        internal ProxyState State
        {
            get { lock (_stateLock) { return _state; } }
        }

        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _transitionGate = new(1, 1);
        private ProxyState _state = ProxyState.Stopped;
        private Task _stopTask;
        private int _pendingStarts;

        // Cancellation token of the current run; tests also wait on it for a stop's cancellation.
        internal CancellationToken RunCancellationToken => _cts?.Token ?? CancellationToken.None;

        // Test seam: called with the phase name after each startup step so tests can inject failures.
        [TestSeam]
        internal Action<string> StartupFaultInjection { get; set; }

        [TestSeam]
        internal Func<string, X509Certificate2> InterceptedCertificateOverride { get; set; }

        [TestSeam]
        internal Func<HttpMessageHandler> DirectHandlerFactory { get; set; }

        [TestSeam]
        internal Action BufferedResponseWriteStarting { get; set; }

        internal void NotifyBufferedResponseWriteStarting() =>
            BufferedResponseWriteStarting?.Invoke();

        // Test seam: called during teardown, after the hosts are stopped.
        [TestSeam]
        internal Action ShutdownFaultInjection { get; set; }

        // Test seam: called at the end of teardown, just before the log is closed.
        [TestSeam]
        internal Action LogCloseFaultInjection { get; set; }

        // Test seam: pause after a live policy rejection, before committing the abort.
        [TestSeam]
        internal Func<Task> BeforeSslConnectionRecheckAbortAsync { get; set; }

        private bool _logOpen;

        // Test seam.
        [TestSeam]
        internal TimeSpan StopDeadline { get; set; } = ProxyShutdownPolicy.Deadline;

        // Accepted connections that were still open when the deadline expired on the last stop.
        internal int AbortedConnectionCount { get; private set; }

        internal IHost PublicHost => _host;
        internal InterceptedHttpHost InterceptedHost => _interceptedHost;

        // Why the last startup or cleanup failed while the proxy is Faulted; for diagnostics.
        internal Exception FaultException { get; private set; }

        private readonly ConcurrentDictionary<int, byte> _openConnections = new();
        private readonly ConcurrentDictionary<Guid, ActiveSslConnection> _sslConnections = new();

        private sealed record ActiveSslConnection(
            SslConnectionRequestEventArgs Request,
            Action Abort,
            CancellationToken Cancellation);

        internal sealed class StreamedResponseFinalizer
        {
            private readonly WebServiceProxy _owner;
            private readonly TaskCompletionSource _completion =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private Action _prepareResponse;
            private Task _work;
            private int _completed;

            internal StreamedResponseFinalizer(
                WebServiceProxy owner,
                int connectionId,
                ClientRequest request,
                ServerResponse response,
                ClientProcessContext processContext,
                bool proxyGenerated,
                CancellationToken cancellationToken)
            {
                _owner = owner;
                ConnectionId = connectionId;
                Request = request;
                Response = response;
                ProcessContext = processContext;
                CancellationToken = cancellationToken;
                ProxyGenerated = proxyGenerated;
            }

            internal int ConnectionId { get; }
            internal ClientRequest Request { get; }
            internal ServerResponse Response { get; }
            internal ClientProcessContext ProcessContext { get; }
            internal CancellationToken CancellationToken { get; }
            internal bool ProxyGenerated { get; }
            internal Task Completion => Volatile.Read(ref _work) ?? _completion.Task;

            internal void Complete(DateTime timestamp, Action prepareResponse, bool bufferedOriginWritten = false)
            {
                if (Interlocked.Exchange(ref _completed, 1) != 0)
                    return;
                _prepareResponse = prepareResponse;
                Volatile.Write(
                    ref _work,
                    _owner.RunStreamedResponseFinalizerAsync(this, timestamp, bufferedOriginWritten));
            }

            internal void PrepareResponse()
            {
                Action prepare = Interlocked.Exchange(ref _prepareResponse, null);
                prepare?.Invoke();
            }

            internal void MarkFinished() => _completion.TrySetResult();
        }

        private readonly Logger _logger = new();
        private static bool _isInitialized = false;
        private static readonly Lazy<CertificateManager> _defaultCertManager = new(() => new(false));
        private static readonly object InitializationGate = new();
        private readonly CertificateManager _certificates;
        private readonly bool _applicationDiagnostics;
        private IHost _host;
        private InterceptedHttpHost _interceptedHost;
        private readonly InterceptedTunnelRegistry _interceptedTunnels = new();
        private ICaptureEgress _egress;
        private CancellationTokenSource _cts;
        private readonly object _streamedResponseFinalizersLock = new();
        private readonly HashSet<StreamedResponseFinalizer> _streamedResponseFinalizers = new();
        private CancellationTokenSource _streamedResponseFinalizationCancellation;
        // Tracks script-cancellation callbacks after a stop budget expires.
        private Task _streamedResponseFinalizationCancelled;
        private bool _acceptingStreamedResponseFinalizers;
        private int _port = -1;
        private volatile ListenEndpoint _listenEndpoint;
        private IReadOnlySet<int> _knownLocalListenerPorts = new HashSet<int>();
        private readonly ManagedReplayConnections _managedConnections = new();

        private int _availableConnectionId;
        private int _availableRequestId;
        private Guid _runId = Guid.NewGuid();

        internal BypassListModel BypassList { get; set; }
        internal AutoResponderRules AutoResponder { get; set; } = new();
        internal BreakpointCoordinator RequestBreakpoints { get; private set; }
        internal ClientProcessResolver ProcessResolver { get; set; } = ClientProcessResolverHost.Shared;
        internal Guid RunId => _runId;

        internal WebServiceProxy(CertificateManager certificates = null, bool applicationDiagnostics = true)
        {
            _certificates = certificates;
            _applicationDiagnostics = applicationDiagnostics;
        }

        private CertificateManager Certificates => _certificates ?? CertManager;

        BypassListModel IWebServiceProxy.BypassList
        {
            get => BypassList;
            set => BypassList = value;
        }

        internal static bool Initialize(string certPath)
        {
            lock (InitializationGate)
            {
                if (_isInitialized)
                    throw new InvalidOperationException("Only call Initialize once.");
                return InitializeCore(certPath, allowCreate: true);
            }
        }

        internal static bool IsInitialized => Volatile.Read(ref _isInitialized);

        internal static bool InitializeExisting(string certPath)
        {
            lock (InitializationGate)
            {
                return _isInitialized || InitializeCore(certPath, allowCreate: false);
            }
        }

        private static bool InitializeCore(string certPath, bool allowCreate)
        {
            if (CertManager.Initialize(allowCreate))
            {
                CertManager.ExportRootCertificate(certPath);
                _isInitialized = true;
                ProxyPublicRootCertificate.RegisterInitializedReader(CertManager.ReadPublicRootCertificate);
            }

            return _isInitialized;
        }

        public void Reset() => Reset(Guid.Empty);

        private void Reset(Guid runId)
        {
            _availableConnectionId = 999;
            _availableRequestId = 0;
            _runId = runId == Guid.Empty ? Guid.NewGuid() : runId;
            _listenEndpoint = null;
            _knownLocalListenerPorts = new HashSet<int>();
            ResetStreamedResponseFinalizers();
        }

        private sealed record ListenEndpoint(IPAddress Address, int Port);

        // Public listener identity is used to refuse forwarding loops.
        internal void SetListenEndpoint(IPAddress address, int port) =>
            _listenEndpoint = port > 0 ? new ListenEndpoint(address ?? IPAddress.Any, port) : null;

        internal IPAddress ListenAddress => _listenEndpoint?.Address;

        internal int ListenPort => _listenEndpoint?.Port ?? 0;

        internal ManagedReplayConnections ManagedConnections => _managedConnections;

        // Admission is run-bound and fails closed during stop or at capacity.
        internal ManagedReplayClientStream OpenManagedConnection(
            Guid runId,
            ManagedReplayHop hop,
            ClientProcessInfo client) =>
            _managedConnections.Connect(runId, hop, client);

        internal bool IsOwnListener(string host, int port)
        {
            ListenEndpoint endpoint = _listenEndpoint;
            return endpoint != null
                && ProxySelfTarget.IsOwnListener(host, port, endpoint.Address, endpoint.Port);
        }

        internal bool IsOwnListenerForEdit(string host, int port) =>
            IsOwnListener(host, port) ||
            (_knownLocalListenerPorts.Contains(port) &&
                ProxySelfTarget.IsLoopbackAlias(host));

        private void ResetStreamedResponseFinalizers()
        {
            CancellationTokenSource previous;
            lock (_streamedResponseFinalizersLock)
            {
                if (_streamedResponseFinalizers.Count != 0)
                    throw new InvalidOperationException("The previous run still has streamed response finalizers.");

                previous = _streamedResponseFinalizationCancellation;
                _streamedResponseFinalizationCancellation = new CancellationTokenSource();
                _streamedResponseFinalizationCancelled = null;
                _acceptingStreamedResponseFinalizers = true;
            }
            previous?.Dispose();
        }

        internal StreamedResponseFinalizer RegisterStreamedResponseFinalizer(
            int connectionId,
            ClientRequest request,
            ServerResponse response,
            ClientProcessContext processContext,
            bool proxyGenerated = false)
        {
            if (TryRegisterStreamedResponseFinalizer(
                    connectionId,
                    request,
                    response,
                    processContext,
                    out StreamedResponseFinalizer finalizer,
                    proxyGenerated))
            {
                return finalizer;
            }
            throw new InvalidOperationException("The proxy is not accepting streamed response finalizers.");
        }

        internal bool TryRegisterStreamedResponseFinalizer(
            int connectionId,
            ClientRequest request,
            ServerResponse response,
            ClientProcessContext processContext,
            out StreamedResponseFinalizer finalizer,
            bool proxyGenerated = false)
        {
            lock (_streamedResponseFinalizersLock)
            {
                if (!_acceptingStreamedResponseFinalizers ||
                    _streamedResponseFinalizationCancellation == null)
                {
                    finalizer = null;
                    return false;
                }

                finalizer = new StreamedResponseFinalizer(
                    this,
                    connectionId,
                    request,
                    response,
                    processContext,
                    proxyGenerated,
                    _streamedResponseFinalizationCancellation.Token);
                _streamedResponseFinalizers.Add(finalizer);
                return true;
            }
        }

        private async Task RunStreamedResponseFinalizerAsync(
            StreamedResponseFinalizer finalizer,
            DateTime timestamp,
            bool bufferedOriginWritten)
        {
            await Task.Yield();
            try
            {
                try
                {
                    finalizer.PrepareResponse();
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    _logger.Log(
                        finalizer.ConnectionId,
                        LogLevel.ERROR,
                        $"Preparing a streamed response capture failed: {ex}");
                }

                try
                {
                    if (bufferedOriginWritten)
                    {
                        BufferedOriginResponseWritten?.Invoke(this, new HttpResponseEventArgs
                        {
                            ConnectionID = finalizer.ConnectionId, Request = finalizer.Request, Response = finalizer.Response,
                            ProcessContext = finalizer.ProcessContext, Timestamp = timestamp, ResponseForwarded = true,
                        });
                        return;
                    }
                    await RaiseReceivedWebResponseAsync(
                        finalizer.ConnectionId,
                        finalizer.Request,
                        finalizer.Response,
                        finalizer.CancellationToken,
                        finalizer.ProcessContext,
                        responseForwarded: true,
                        timestamp: timestamp,
                        proxyGenerated: finalizer.ProxyGenerated).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    _logger.Log(
                        finalizer.ConnectionId,
                        LogLevel.ERROR,
                        $"Streamed response finalization failed: {ex}");
                }
            }
            finally
            {
                lock (_streamedResponseFinalizersLock)
                {
                    _streamedResponseFinalizers.Remove(finalizer);
                }
                finalizer.MarkFinished();
            }
        }

        // Response recording survives script cancellation.
        // After the budget, scripts not yet started never start; recording still receives one grace period.
        // Work beyond the grace faults the proxy and remains for retry.
        private async Task DrainStreamedResponseFinalizersAsync(CancellationToken budget)
        {
            Task drained = StopAcceptingStreamedResponseFinalizers();
            if (await EndsWithinAsync(drained, budget).ConfigureAwait(false))
                return;

            _logger.Log(
                0,
                LogLevel.WARN,
                "Stop deadline expired while streamed responses were still being recorded; cutting their scripts short.");
            Task cancelled = CancelStreamedResponseFinalization();
            using var grace = new CancellationTokenSource(ProxyShutdownPolicy.FinalizationGrace);
            if (await EndsWithinAsync(Task.WhenAll(drained, cancelled), grace.Token).ConfigureAwait(false))
                return;

            _logger.Log(0, LogLevel.ERROR, "Streamed responses were still being recorded after the stop deadline.");
            throw new TimeoutException("Streamed responses were still being recorded after the stop deadline.");
        }

        // Closing admission drains finalizers and any earlier script-cancellation callbacks.
        private Task StopAcceptingStreamedResponseFinalizers()
        {
            lock (_streamedResponseFinalizersLock)
            {
                _acceptingStreamedResponseFinalizers = false;
                var pending = new List<Task>(_streamedResponseFinalizers.Count + 1);
                foreach (StreamedResponseFinalizer finalizer in _streamedResponseFinalizers)
                {
                    pending.Add(finalizer.Completion);
                }
                if (_streamedResponseFinalizationCancelled != null)
                {
                    pending.Add(_streamedResponseFinalizationCancelled);
                }
                return Task.WhenAll(pending);
            }
        }

        // Cancel scripts once outside the lock; callbacks are asynchronous and retained for later stops.
        private Task CancelStreamedResponseFinalization()
        {
            CancellationTokenSource cancellation;
            lock (_streamedResponseFinalizersLock)
            {
                if (_streamedResponseFinalizationCancelled != null)
                    return _streamedResponseFinalizationCancelled;
                cancellation = _streamedResponseFinalizationCancellation;
            }
            if (cancellation == null)
                return Task.CompletedTask;

            Task cancelled = CancelStreamedResponseFinalizationAsync(cancellation);
            lock (_streamedResponseFinalizersLock)
            {
                _streamedResponseFinalizationCancelled = cancelled;
            }
            return cancelled;
        }

        private async Task CancelStreamedResponseFinalizationAsync(CancellationTokenSource cancellation)
        {
            try
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                if (_applicationDiagnostics)
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"A streamed response cancellation callback failed: {ex}");
                }
                _logger.Log(0, LogLevel.ERROR, "A streamed response cancellation callback failed.");
            }
        }

        private static async Task<bool> EndsWithinAsync(Task task, CancellationToken deadline)
        {
            try
            {
                await task.WaitAsync(deadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // At a tie, the task's completed state wins.
            }
            if (!task.IsCompleted)
                return false;
            await task.ConfigureAwait(false);
            return true;
        }

        private void DisposeStreamedResponseFinalization()
        {
            CancellationTokenSource cancellation;
            lock (_streamedResponseFinalizersLock)
            {
                if (_streamedResponseFinalizers.Count != 0)
                    throw new InvalidOperationException("Streamed response finalizers are still active.");

                cancellation = _streamedResponseFinalizationCancellation;
                _streamedResponseFinalizationCancellation = null;
                _streamedResponseFinalizationCancelled = null;
                _acceptingStreamedResponseFinalizers = false;
            }
            cancellation?.Dispose();
        }

        // Direct handler shared by production and tests. Cookies are disabled so a
        // capture-wide cookie jar never injects one client's cookies into another's requests.
        internal static HttpClientHandler CreateDirectHandler() => DirectCaptureEgress.CreateHandler();

        internal static void AddRequestReaderServices(
            IServiceCollection services,
            ProxyRequestReadPolicy policy = null,
            ProxyRequestBufferBudget budget = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            policy ??=
                ProxyRequestReadPolicy.Default;
            budget ??=
                ProxyRequestBufferBudget.Shared;
            services.AddSingleton(policy);
            services.AddSingleton(budget);
            services.AddSingleton<
                InitialProxyRequestReader>();
        }

        internal static CertificateManager CertManager => _defaultCertManager.Value;

        internal static ProxyRequestReadPolicy RequestReadPolicy(WebServiceProxyOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.BodyTimeoutSeconds is < 0 or > 1800)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options), "The total request-body timeout must be at most 1800 seconds.");
            }
            return options.BodyTimeoutSeconds == 0
                ? ProxyRequestReadPolicy.Default
                : ProxyRequestReadPolicy.Default with
                {
                    BodyTotalTimeout = TimeSpan.FromSeconds(options.BodyTimeoutSeconds),
                };
        }

        internal static WebServiceProxy CreateProxy()
        {
            if (!_isInitialized)
            {
                throw new InvalidOperationException("Please call Initialize first.");
            }

            return new WebServiceProxy();
        }

        public async Task StartProxyAsync(
            WebServiceProxyOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.GatewayConfiguration == null)
            {
                throw new ArgumentException("An explicit capture gateway configuration is required.", nameof(options));
            }
            RequestReadPolicy(options);
            if (options.Port <= 0 || options.Port > IPEndPoint.MaxPort)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    options.Port,
                    "The public proxy port must be between 1 and 65535.");
            }

            // Counted before the gate is awaited so a concurrent stop can never mistake a
            // start that already owns (or is about to own) the gate for an idle proxy.
            Interlocked.Increment(ref _pendingStarts);
            try
            {
                await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (State == ProxyState.Faulted)
                    {
                        throw new InvalidOperationException(
                            "The proxy is Faulted and may hold unreleased resources. Call StopProxyAsync and wait for it to succeed before starting again.");
                    }

                    if (State != ProxyState.Stopped)
                    {
                        throw new InvalidOperationException(
                            $"The proxy cannot start while it is {State}.");
                    }

                    StartupFaultInjection?.Invoke("GateAcquired");

                    // Created before Starting is published so a stop that arrives during startup
                    // always has a token to cancel.
                    _cts = options.RequestBreakpoints != null && options.BreakpointCaptureEnding.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(options.BreakpointCaptureEnding)
                        : new CancellationTokenSource();
                    SetState(ProxyState.Starting);
                    FaultException = null;
                    AbortedConnectionCount = 0;
                    try
                    {
                        await StartCoreAsync(options, cancellationToken).ConfigureAwait(false);
                        SetState(ProxyState.Running);
                    }
                    catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                    {
                        await RollBackPartialStartAsync(ex).ConfigureAwait(false);
                        throw;
                    }
                }
                finally
                {
                    _transitionGate.Release();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _pendingStarts);
            }
        }

        private async Task RollBackPartialStartAsync(Exception startFailure)
        {
            _logger.Log(0, LogLevel.ERROR, $"Proxy startup failed, rolling back: {startFailure}");
            try
            {
                await TearDownAsync(null).ConfigureAwait(false);
                SetState(ProxyState.Stopped);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                if (_applicationDiagnostics)
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"Proxy startup rollback failed: {ex}");
                }
                _logger.Log(0, LogLevel.ERROR, "Proxy startup rollback failed.");
                FaultException = new AggregateException(
                    "Proxy startup failed and its rollback also failed.",
                    startFailure,
                    ex);
                SetState(ProxyState.Faulted);
            }
        }

        private async Task StartCoreAsync(
            WebServiceProxyOptions options,
            CancellationToken cancellationToken)
        {
            if (_host != null || _interceptedHost != null)
            {
                throw new InvalidOperationException("The proxy is already running.");
            }

            Reset(options.RunId);
            _knownLocalListenerPorts = (options.KnownLocalListenerPorts ?? Array.Empty<int>())
                .Append(options.Port)
                .Where(port => port > 0)
                .ToHashSet();
            if (options.RequestBreakpoints != null)
            {
                options.RequestBreakpoints.ClaimForRun(options.ListenAddress, options.BreakpointCaptureEnding);
                RequestBreakpoints = options.RequestBreakpoints;
            }

            using var startCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _cts.Token);

            _logOpen = true;
            _logger.InitLog(options.LogFilePath, options.CurrentLogLevel);
            StartupFaultInjection?.Invoke("LoggerInitialized");
            startCts.Token.ThrowIfCancellationRequested();
            _port = options.Port;
            _openConnections.Clear();

            CaptureGatewayConfiguration gateway = options.GatewayConfiguration;
            GatewayLoopGuard loopGuard = null;
            if (gateway is UpstreamGatewayConfiguration upstream)
            {
                loopGuard = new(options.ListenAddress ?? IPAddress.Any, options.Port);
                foreach (int listenerPort in options.KnownLocalListenerPorts ?? Array.Empty<int>())
                {
                    if (listenerPort == options.Port)
                    {
                        continue;
                    }
                    loopGuard.AddListener(IPAddress.Any, listenerPort);
                }
                GatewayCredentialSnapshot credential = null;
                if (upstream.CredentialId is Guid credentialId)
                {
                    if (options.GatewayCredentialStore == null)
                    {
                        throw new CapturePrerequisiteException(CaptureOperationFailure.GatewayCredentialUnavailable);
                    }
                    (GatewayCredentialFailure failure, GatewayCredentialSnapshot value) =
                        await Task.Run(
                            () =>
                            {
                                GatewayCredentialFailure result =
                                    options.GatewayCredentialStore.Resolve(
                                        credentialId,
                                        upstream.Endpoint,
                                        out GatewayCredentialSnapshot snapshot);
                                return (result, snapshot);
                            },
                            startCts.Token).ConfigureAwait(false);
                    credential = value;
                    if (failure != GatewayCredentialFailure.None)
                    {
                        credential?.Dispose();
                        throw new CapturePrerequisiteException(CaptureOperationFailure.GatewayCredentialUnavailable);
                    }
                }
                bool credentialTransferred = false;
                try
                {
                    _egress = new UpstreamCaptureEgress(upstream, credential, loopGuard);
                    credentialTransferred = true;
                }
                catch (ArgumentException) when (credential != null)
                {
                    throw new CapturePrerequisiteException(CaptureOperationFailure.GatewayCredentialUnavailable);
                }
                finally
                {
                    if (!credentialTransferred)
                    {
                        credential?.Dispose();
                    }
                }
            }
            else if (gateway is DirectGatewayConfiguration)
            {
                _egress = new DirectCaptureEgress(DirectHandlerFactory?.Invoke() ?? CreateDirectHandler());
            }
            else
            {
                throw new CapturePrerequisiteException(CaptureOperationFailure.GatewayConfigurationInvalid);
            }
            ProxyRequestReadPolicy requestPolicy = RequestReadPolicy(options);

            // The public listener handles forward-proxy CONNECT requests. The
            // private listeners handle cleartext HTTP/1.1 or terminate TLS and
            // let Kestrel negotiate HTTP/1.1 or HTTP/2.
            var interceptedApplication = new InterceptedProxyApplication(
                this,
                _egress,
                _interceptedTunnels,
                _logger,
                requestReadPolicy: requestPolicy,
                stoppingToken: _cts.Token);
            var http3Application = new Http3ProxyApplication(
                this, interceptedApplication.InvokeAsync, _logger, _cts.Token);
            bool http3Supported = QuicListener.IsSupported;
            bool disableHttp3 = options.DisableHttp3 || gateway.Mode == CaptureGatewayMode.Upstream;
            bool http3Enabled = http3Supported && !disableHttp3;
            if (!http3Supported && !disableHttp3)
                _logger.Log(0, LogLevel.WARN, "Native HTTP/3 capture is unavailable because this platform does not support QUIC; HTTP/1.1 and HTTP/2 remain available.");
            _interceptedHost = new InterceptedHttpHost(
                SelectInterceptedCertificate,
                interceptedApplication.InvokeAsync,
                interceptedApplication.RawHttp1Requests,
                interceptedApplication.RequestReadPolicy);
            await _interceptedHost.StartAsync(startCts.Token).ConfigureAwait(false);
            loopGuard?.AddListener(IPAddress.Loopback, _interceptedHost.Port);
            loopGuard?.AddListener(IPAddress.Loopback, _interceptedHost.PlainPort);
            StartupFaultInjection?.Invoke("InterceptedStarted");
            startCts.Token.ThrowIfCancellationRequested();

            // Minimal host: no default configuration sources, and no RunAsync. StartAsync
            // binds the listener, so a bind failure surfaces here instead of in a lost task.
            var host = new HostBuilder()
                .ConfigureWebHost(webBuilder =>
                {
                    webBuilder.UseKestrel(serverOptions =>
                    {
                        serverOptions.Listen(options.ListenAddress ?? IPAddress.Any, _port, listenOptions =>
                            BuildConnectionPipeline(listenOptions, options.Shaping));
                        if (http3Enabled)
                        {
                            serverOptions.Limits.MinRequestBodyDataRate = null;
                            serverOptions.Limits.MaxRequestBodySize = null;
                            serverOptions.Listen(options.ListenAddress ?? IPAddress.Any, _port, listenOptions =>
                                http3Application.ConfigureListener(listenOptions, SelectHttp3Certificate));
                        }
                    });
                    webBuilder.UseSockets(socketOptions =>
                    {
                        socketOptions.CreateBoundListenSocket = CreateExclusiveListenSocket;
                    });
                    webBuilder.ConfigureServices(services =>
                    {
                        if (http3Enabled)
                        {
                            ServiceDescriptor quicFactory = services.Single(service =>
                                service.ServiceType == typeof(IMultiplexedConnectionListenerFactory));
                            Type factoryType = quicFactory.ImplementationType ??
                                throw new InvalidOperationException("The QUIC transport factory registration has no implementation type.");
                            services.Remove(quicFactory);
                            services.AddSingleton<IMultiplexedConnectionListenerFactory>(provider => new Http3ListenerFactory(
                                (IMultiplexedConnectionListenerFactory)ActivatorUtilities.CreateInstance(provider, factoryType), _logger));
                        }
                        services.AddSingleton(Certificates);
                        services.AddSingleton(_egress);
                        services.AddSingleton(_logger);
                        services.AddSingleton(this);
                        services.AddSingleton(_interceptedHost);
                        services.AddSingleton(_interceptedTunnels);
                        AddRequestReaderServices(
                            services, requestPolicy);
                        services.AddSingleton<ForwardProxyConnectionHandler>();
                    });
                    webBuilder.Configure(app => app.Run(http3Application.InvokeAsync));
                })
                .Build();
            _host = host;

            _logger.Log(0, LogLevel.INFO, $"Kestrel proxy starting on port {_port}");
            SetListenEndpoint(options.ListenAddress ?? IPAddress.Any, _port);
            options.BreakpointRunStarting?.Invoke();
            await host.StartAsync(startCts.Token).ConfigureAwait(false);
            if (http3Enabled)
                _logger.Log(0, LogLevel.INFO, $"Native HTTP/3 capture listening on UDP port {_port}; clients must route QUIC to this endpoint.");
            StartupFaultInjection?.Invoke("PublicStarted");
            startCts.Token.ThrowIfCancellationRequested();

            var managedPipeline = new ConnectionBuilder(host.Services);
            BuildConnectionPipeline(managedPipeline, options.Shaping);
            _managedConnections.Open(_runId, managedPipeline.Build(), _cts.Token);
        }

        // Shared pipeline for socket and managed replay connections.
        private static void BuildConnectionPipeline(IConnectionBuilder pipeline, NetworkShapingController shaping)
        {
            if (shaping != null)
            {
                pipeline.UseNetworkShaping(shaping);
            }

            pipeline.UseConnectionHandler<ForwardProxyConnectionHandler>();
        }

        // Kestrel does not set SO_EXCLUSIVEADDRUSE, so on Windows a wildcard bind can succeed
        // over another application's loopback bind of the same port. Bind exclusively instead.
        internal static Socket CreateExclusiveListenSocket(EndPoint endpoint)
        {
            var ipEndPoint = (IPEndPoint)endpoint;
            var socket = new Socket(
                ipEndPoint.AddressFamily,
                SocketType.Stream,
                ProtocolType.Tcp);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    socket.ExclusiveAddressUse = true;
                }

                if (ipEndPoint.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    socket.DualMode = true;
                }

                socket.Bind(ipEndPoint);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private void SetState(ProxyState state)
        {
            lock (_stateLock)
            {
                _state = state;
            }
        }

        private X509Certificate2 SelectInterceptedCertificate(
            int listenerPort,
            IPAddress relayAddress,
            int relayPort,
            string hostName)
        {
            _interceptedTunnels.TryGet(
                listenerPort,
                relayAddress,
                relayPort,
                out var tunnel);
            if (tunnel != null &&
                tunnel.TryMarkTlsCompleted())
            {
                RaiseCompletedSslConnectionRequest(
                    tunnel.ConnectionId,
                    tunnel.ConnectRequest,
                    tunnel.ProcessContext);
            }

            // Prefer SNI, but CONNECT still supplies the destination for clients
            // that omit SNI, such as some IP-literal or legacy callers.
            string certificateHost = !string.IsNullOrWhiteSpace(hostName)
                ? hostName
                : tunnel?.ConnectRequest.Host ?? "localhost";
            return InterceptedCertificateOverride?.Invoke(certificateHost) ??
                Certificates.GetCertificateForHost(certificateHost);
        }

        private X509Certificate2 SelectHttp3Certificate(string hostName)
        {
            if (!HostAuthority.TryNormalizeHost(hostName, out string host) ||
                BypassList?.IsBypassed(host) == true)
            {
                _logger.Log(0, LogLevel.WARN, "Rejected native HTTP/3 TLS interception: a non-bypassed SNI host name is required.");
                throw new InvalidOperationException("Native HTTP/3 requires a non-bypassed SNI host name.");
            }
            return InterceptedCertificateOverride?.Invoke(host) ?? Certificates.GetCertificateForHost(host);
        }

        // Concurrent callers share one stop operation, and the first caller's progress wins.
        // A start that already owns the gate is not bypassed: stop queues behind it (cancelling it
        // if it has published its token) and then stops whatever it produced.
        public Task StopProxyAsync(IProgress<WebProxyStopProgress> progress = null)
        {
            lock (_stateLock)
            {
                if (_state == ProxyState.Stopped &&
                    Volatile.Read(ref _pendingStarts) == 0 &&
                    !HasOutstandingResources)
                {
                    return Task.CompletedTask;
                }

                // Task.Run keeps the teardown off the caller's (UI) context.
                return _stopTask ??= Task.Run(() => StopCoreAsync(progress));
            }
        }

        private async Task StopCoreAsync(IProgress<WebProxyStopProgress> progress)
        {
            // No managed replay connection is admitted once a stop begins.
            _managedConnections.Close();

            // Cancel before taking the gate so a start in progress aborts promptly.
            await CancelRunAsync().ConfigureAwait(false);

            await _transitionGate.WaitAsync().ConfigureAwait(false);
            var stopped = false;
            try
            {
                if (State == ProxyState.Stopped && !HasOutstandingResources)
                    return;

                SetState(ProxyState.Stopping);
                try
                {
                    await TearDownAsync(progress).ConfigureAwait(false);
                    FaultException = null;
                    SetState(ProxyState.Stopped);
                    stopped = true;
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    // Stays Faulted; calling stop again retries the cleanup.
                    FaultException = ex;
                    SetState(ProxyState.Faulted);
                    throw;
                }
            }
            finally
            {
                // Retire the shared stop task while the gate is still held, so a restart
                // can never be joined by (or stopped through) a stale stop operation.
                lock (_stateLock)
                {
                    _stopTask = null;
                }

                _transitionGate.Release();
                if (stopped)
                {
                    try
                    {
                        ProxyStopped?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                    {
                        if (_applicationDiagnostics)
                        {
                            PublicUtilities.AppLog(LogLevel.ERROR, $"Proxy stopped observer failed: {ex}");
                        }
                        _logger.Log(0, LogLevel.ERROR, "Proxy stopped observer failed.");
                    }
                }
            }
        }

        // True while anything started by a run (hosts, client, token sources, log) is still owned.
        internal bool HasOutstandingResources =>
            _host != null || _interceptedHost != null || _egress != null ||
            _cts != null || _streamedResponseFinalizationCancellation != null || _logOpen;

        // Failed stop may leave run-owned connections or response finalizers able to call the capture.
        internal bool HasUnfinishedRunWork
        {
            get
            {
                if (!_openConnections.IsEmpty || _managedConnections.ActiveCount != 0)
                    return true;
                lock (_streamedResponseFinalizersLock)
                {
                    return _streamedResponseFinalizers.Count != 0 ||
                        _streamedResponseFinalizationCancelled is { IsCompleted: false };
                }
            }
        }

        // The callbacks belong to in-flight work. One that throws must not abort the stop or a
        // rollback before cleanup (or before the shared stop task is retired), so the failure is
        // logged and cleanup continues. Cancellation has still been requested at that point.
        private async Task CancelRunAsync()
        {
            var cts = _cts;
            if (cts == null)
                return;

            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // A finished teardown already disposed the token source; there is nothing left to cancel.
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                if (_applicationDiagnostics)
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"A proxy cancellation callback failed: {ex}");
                }
                _logger.Log(0, LogLevel.ERROR, "A proxy cancellation callback failed.");
            }
        }

        private async Task TearDownAsync(IProgress<WebProxyStopProgress> progress)
        {
            if (!HasOutstandingResources)
                return;

            var totalStopwatch = Stopwatch.StartNew();
            List<Exception> disposalFailures = new();
            await CancelRunAsync().ConfigureAwait(false);
            if (RequestBreakpoints != null)
                await RequestBreakpoints.StopAcceptingAndDrainAsync().ConfigureAwait(false);

            // One budget covers managed connections, hosts, and forwarded-response finalizers.
            using var budget = new CancellationTokenSource();
            budget.CancelAfter(StopDeadline);
            using var deadlineRegistration = budget.Token.Register(() =>
            {
                AbortedConnectionCount = _openConnections.Count;
                if (AbortedConnectionCount > 0)
                {
                    _logger.Log(
                        0,
                        LogLevel.WARN,
                        $"Stop deadline expired with {AbortedConnectionCount} open connection(s); aborting them.");
                }
            });

            // Drain managed pipelines before stopping services they use; a failed drain is retried by later stop.
            if (!await _managedConnections.AbortAndDrainAsync(budget.Token).ConfigureAwait(false))
            {
                _logger.Log(0, LogLevel.ERROR, "Managed replay connections did not end within the stop deadline.");
                throw new TimeoutException("Managed replay connections did not end within the stop deadline.");
            }

            var publicHost = _host;
            var interceptedHost = _interceptedHost;
            var publicTask = publicHost == null
                ? Task.FromResult<Exception>(null)
                : StopPublicHostAsync(publicHost, progress, totalStopwatch, budget.Token);
            var interceptedTask = interceptedHost == null
                ? Task.FromResult<Exception>(null)
                : StopInterceptedHostAsync(interceptedHost, progress, totalStopwatch, budget.Token);
            var results = await Task.WhenAll(publicTask, interceptedTask).ConfigureAwait(false);
            foreach (var failure in results)
            {
                if (failure != null)
                    disposalFailures.Add(failure);
            }

            await DrainStreamedResponseFinalizersAsync(budget.Token).ConfigureAwait(false);
            ShutdownFaultInjection?.Invoke();

            if (disposalFailures.Count != 0)
            {
                throw new AggregateException(
                    "One or more proxy hosts could not be disposed.",
                    disposalFailures);
            }

            if (_egress != null)
            {
                await _egress.DisposeAsync().ConfigureAwait(false);
                _egress = null;
            }
            RequestBreakpoints = null;
            _cts?.Dispose();
            _cts = null;
            DisposeStreamedResponseFinalization();

            _logger.Log(
                0,
                LogLevel.INFO,
                $"Proxy hosts stopped in {totalStopwatch.Elapsed}.");
            LogCloseFaultInjection?.Invoke();
            try
            {
                await Task.Run(_logger.CloseLog).ConfigureAwait(false);
            }
            finally
            {
                _logOpen = false;
            }
        }

        // Returns a disposal failure to report, or null. A host that stopped but failed to
        // dispose stays referenced so a later stop can retry.
        private async Task<Exception> StopPublicHostAsync(
            IHost host,
            IProgress<WebProxyStopProgress> progress,
            Stopwatch totalStopwatch,
            CancellationToken deadline)
        {
            var hostDisposed = false;
            var phaseStopwatch = Stopwatch.StartNew();
            progress?.Report(new WebProxyStopProgress(
                WebProxyStopPhase.StoppingPublicListener,
                totalStopwatch.Elapsed));
            try
            {
                await ProxyHostShutdown.StopAndDisposeAsync(host, deadline).ConfigureAwait(false);
                hostDisposed = true;
                return null;
            }
            catch (ProxyHostDisposalException ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                _logger.Log(0, LogLevel.ERROR, $"Error disposing proxy host: {ex}");
                return ex;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                hostDisposed = true;
                _logger.Log(0, LogLevel.ERROR, $"Error stopping proxy: {ex.Message}");
                return null;
            }
            finally
            {
                if (hostDisposed)
                {
                    _host = null;
                    _listenEndpoint = null;
                }
                _logger.Log(
                    0,
                    LogLevel.INFO,
                    $"Public proxy host stopped in {phaseStopwatch.Elapsed}.");
            }
        }

        private async Task<Exception> StopInterceptedHostAsync(
            InterceptedHttpHost host,
            IProgress<WebProxyStopProgress> progress,
            Stopwatch totalStopwatch,
            CancellationToken deadline)
        {
            var disposed = false;
            var phaseStopwatch = Stopwatch.StartNew();
            progress?.Report(new WebProxyStopProgress(
                WebProxyStopPhase.StoppingInterceptedListener,
                totalStopwatch.Elapsed));
            try
            {
                await host.StopAndDisposeAsync(deadline).ConfigureAwait(false);
                disposed = true;
                return null;
            }
            catch (ProxyHostDisposalException ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                _logger.Log(0, LogLevel.ERROR, $"Error disposing intercepted proxy: {ex}");
                return ex;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                disposed = true;
                _logger.Log(0, LogLevel.ERROR, $"Error stopping intercepted proxy: {ex.Message}");
                return null;
            }
            finally
            {
                if (disposed)
                {
                    _interceptedHost = null;
                }
                _logger.Log(
                    0,
                    LogLevel.INFO,
                    $"Intercepted proxy host stopped in {phaseStopwatch.Elapsed}.");
            }
        }

        internal int GetNextConnectionID()
        {
            return Interlocked.Increment(ref _availableConnectionId);
        }

        internal int GetNextRequestID()
        {
            return Interlocked.Increment(ref _availableRequestId);
        }

        internal bool RaiseReceivedInitialConnection(
            int connectionID,
            string remoteEndPoint,
            ClientProcessContext processContext = null)
        {
            if (_cts?.IsCancellationRequested == true)
            {
                return false;
            }

            var args = new InitialConnectionEventArgs
            {
                ConnectionID = connectionID,
                Timestamp = DateTime.Now,
                RemoteEndPoint = remoteEndPoint,
                AcceptConnection = true,
                ProcessContext = processContext,
            };

            ReceivedInitialConnection?.Invoke(this, args);
            if (args.AcceptConnection)
            {
                _openConnections.TryAdd(connectionID, 0);
            }

            return args.AcceptConnection;
        }

        internal async Task<bool> RaiseReceivedSslConnectionRequestAsync(
            int connectionID,
            string clientIP,
            ClientRequest request,
            CancellationToken cancellationToken,
            ClientProcessContext processContext = null)
        {
            if (_cts?.IsCancellationRequested == true || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            request.Egress = EgressProvenance.NotForwarded;
            var args = new SslConnectionRequestEventArgs
            {
                ConnectionID = connectionID,
                Timestamp = DateTime.Now,
                ClientIP = clientIP,
                Request = request,
                AcceptConnection = true,
                ProcessContext = processContext,
            };

            bool observersAccepted = InvokeVetoObservers(
                ReceivedSslConnectionRequest,
                args,
                eventArgs => eventArgs.AcceptConnection);
            args.AcceptConnection = observersAccepted;
            var policy = SslConnectionRequestPolicyAsync;
            bool policyAccepted = policy == null ||
                await policy(args, cancellationToken).ConfigureAwait(false);
            args.AcceptConnection = observersAccepted && policyAccepted;
            return args.AcceptConnection &&
                _cts?.IsCancellationRequested != true &&
                !cancellationToken.IsCancellationRequested;
        }

        internal Guid TrackSslConnection(
            int connectionID,
            string clientIP,
            ClientRequest request,
            Action abort,
            CancellationToken cancellationToken)
        {
            var args = new SslConnectionRequestEventArgs
            {
                ConnectionID = connectionID,
                Timestamp = DateTime.Now,
                ClientIP = clientIP,
                Request = CopyConnectRequest(request),
                AcceptConnection = true
            };
            Guid registration = Guid.NewGuid();
            if (!_sslConnections.TryAdd(
                registration,
                new ActiveSslConnection(args, abort, cancellationToken)))
            {
                throw new InvalidOperationException("The SSL connection registration already exists.");
            }
            return registration;
        }

        internal void UntrackSslConnection(Guid registration) =>
            _sslConnections.TryRemove(registration, out _);

        public Task RecheckSslConnectionsAsync(
            Func<SslConnectionRequestEventArgs, CancellationToken, Task<bool>> policy,
            Action<Action> applyRejection,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(policy);
            ArgumentNullException.ThrowIfNull(applyRejection);
            // Registration precedes the initial policy check. A connection is either in
            // this snapshot or checks the newly enabled script as a new CONNECT.
            return Parallel.ForEachAsync(
                _sslConnections.ToArray(),
                cancellationToken,
                async (entry, token) =>
                {
                    ActiveSslConnection connection = entry.Value;
                    if (connection.Cancellation.IsCancellationRequested)
                        return;

                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                        token, connection.Cancellation);
                    var args = new SslConnectionRequestEventArgs
                    {
                        ConnectionID = connection.Request.ConnectionID,
                        Timestamp = connection.Request.Timestamp,
                        ClientIP = connection.Request.ClientIP,
                        Request = CopyConnectRequest(connection.Request.Request),
                        AcceptConnection = true
                    };
                    bool accepted = await policy(args, linked.Token).ConfigureAwait(false);
                    if (accepted || linked.IsCancellationRequested)
                        return;

                    if (BeforeSslConnectionRecheckAbortAsync != null)
                        await BeforeSslConnectionRecheckAbortAsync().ConfigureAwait(false);

                    bool aborted = false;
                    applyRejection(() =>
                    {
                        if (!linked.IsCancellationRequested &&
                            _sslConnections.TryGetValue(entry.Key, out var current) &&
                            ReferenceEquals(current, connection))
                        {
                            connection.Abort();
                            aborted = true;
                        }
                    });
                    if (aborted)
                    {
                        _logger.Log(connection.Request.ConnectionID, LogLevel.INFO,
                            "Aborted active SSL connection rejected by the enabled script.");
                    }
                });
        }

        private static ClientRequest CopyConnectRequest(ClientRequest request)
        {
            var copy = new ClientRequest
            {
                RequestNumber = request.RequestNumber,
                Version = request.Version,
                StreamId = request.StreamId,
                Scheme = request.Scheme,
                Host = request.Host,
                Port = request.Port,
                Method = request.Method,
                Path = request.Path,
                BodyBytes = request.BodyBytes == null ? null : (byte[])request.BodyBytes.Clone()
            };
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                foreach (string value in header.Value)
                    copy.Headers.Add(header.Key, value);
            }
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.ContentHeaders)
            {
                foreach (string value in header.Value)
                    copy.ContentHeaders.Add(header.Key, value);
            }
            return copy;
        }

        internal void RaiseCompletedSslConnectionRequest(
            int connectionID,
            ClientRequest request,
            ClientProcessContext processContext = null)
        {
            CompletedSslConnectionRequest?.Invoke(this,
                new SslConnectionCompletionEventArgs
                {
                    ConnectionID = connectionID,
                    Timestamp = DateTime.Now,
                    Request = request,
                    ProcessContext = processContext,
                });
        }

        internal void RaiseCleartextConnectEstablished(
            int connectionID,
            ClientRequest request,
            ClientProcessContext processContext = null)
        {
            request.Scheme =
                Uri.UriSchemeHttp;
            CleartextConnectEstablished?.Invoke(
                this,
                new CleartextConnectEstablishedEventArgs
                {
                    ConnectionID =
                        connectionID,
                    Request =
                        request,
                    ProcessContext =
                        processContext,
                });
        }

        internal void RaiseFailedSslConnectionRequest(
            int connectionID,
            Exception ex,
            ClientProcessContext processContext = null)
        {
            FailedSslConnectionRequest?.Invoke(this,
                new ConnectionFailureEventArgs
                {
                    ConnectionID = connectionID,
                    Timestamp = DateTime.Now,
                    Exception = ex,
                    ProcessContext = processContext,
                });
        }

        internal async Task<bool> RaiseReceivedWebRequestAsync(
            int connectionID,
            ClientRequest request,
            CancellationToken cancellationToken,
            ClientProcessContext processContext = null,
            ManagedReplayHop managedReplay = null)
        {
            if (_cts?.IsCancellationRequested == true || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            request.Egress = EgressProvenance.NotForwarded;
            var args = new HttpRequestEventArgs
            {
                ConnectionID = connectionID,
                Timestamp = DateTime.Now,
                Request = request,
                AcceptRequest = true,
                ProcessContext = processContext,
                ManagedReplay = managedReplay,
            };

            bool observersAccepted = InvokeVetoObservers(
                ReceivedWebRequest,
                args,
                eventArgs => eventArgs.AcceptRequest);
            args.AcceptRequest = observersAccepted;
            var policy = WebRequestPolicyAsync;
            bool policyAccepted = policy == null ||
                await policy(args, cancellationToken).ConfigureAwait(false);
            args.AcceptRequest = observersAccepted && policyAccepted;
            return args.AcceptRequest &&
                _cts?.IsCancellationRequested != true &&
                !cancellationToken.IsCancellationRequested;
        }

        internal bool SelectRequestEgress(
            int connectionID,
            ClientRequest request,
            ClientProcessContext processContext,
            ICaptureEgress egress,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(egress);
            if (cancellationToken.IsCancellationRequested || _cts?.IsCancellationRequested == true)
            {
                return false;
            }

            EgressProvenance provenance = egress.Provenance;
            if (provenance is not (EgressProvenance.Direct or EgressProvenance.Upstream))
            {
                return false;
            }
            if (request.Egress == provenance)
            {
                return true;
            }
            if (request.Egress != EgressProvenance.NotForwarded)
            {
                return false;
            }

            var args = new RequestEgressEventArgs
            {
                ConnectionID = connectionID,
                Request = request,
                ProcessContext = processContext,
                Egress = provenance,
            };
            EventHandler<RequestEgressEventArgs> handlers = RequestEgressSelected;
            if (handlers != null)
            {
                foreach (EventHandler<RequestEgressEventArgs> handler in handlers.GetInvocationList())
                {
                    try
                    {
                        handler(this, args);
                    }
                    catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                    {
                        args.CaptureSucceeded = false;
                    }
                    if (!args.CaptureSucceeded)
                    {
                        return false;
                    }
                }
            }

            request.Egress = provenance;
            return !cancellationToken.IsCancellationRequested && _cts?.IsCancellationRequested != true;
        }

        internal RequestEgressCorrectionResult CorrectRequestEgress(
            int connectionID,
            ClientRequest request,
            ClientProcessContext processContext)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Egress == EgressProvenance.NotForwarded)
            {
                return RequestEgressCorrectionResult.NotNeeded;
            }
            if (request.Egress is not (EgressProvenance.Direct or EgressProvenance.Upstream))
            {
                return RequestEgressCorrectionResult.NotNeeded;
            }

            request.Egress = EgressProvenance.NotForwarded;
            var args = new RequestEgressEventArgs
            {
                ConnectionID = connectionID,
                Request = request,
                ProcessContext = processContext,
                Egress = EgressProvenance.NotForwarded,
            };
            EventHandler<RequestEgressEventArgs> handlers = RequestEgressCorrected;
            if (handlers == null)
            {
                return RequestEgressCorrectionResult.Corrected;
            }
            foreach (EventHandler<RequestEgressEventArgs> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(this, args);
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    args.CaptureSucceeded = false;
                }
            }
            if (args.CaptureSucceeded)
            {
                return RequestEgressCorrectionResult.Corrected;
            }
            if (!args.FailureReported)
            {
                _logger.Log(
                    connectionID,
                    LogLevel.WARN,
                    "Request egress correction could not be recorded " + "(capture.egress-correction).");
            }
            return RequestEgressCorrectionResult.Failed;
        }

        internal bool RaiseRequestIntervention(
            int connectionID,
            ClientRequest request,
            ResponseIntervention intervention,
            ClientProcessContext processContext,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested || _cts?.IsCancellationRequested == true)
                return false;

            var args = new RequestInterventionEventArgs
            {
                ConnectionID = connectionID,
                Timestamp = DateTime.Now,
                Request = request,
                Intervention = intervention,
                ProcessContext = processContext,
            };
            EventHandler<RequestInterventionEventArgs> handlers = RequestIntervention;
            if (handlers != null)
            {
                foreach (EventHandler<RequestInterventionEventArgs> handler in handlers.GetInvocationList())
                {
                    try
                    {
                        handler(this, args);
                    }
                    catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                    {
                        args.CaptureSucceeded = false;
                        _logger.Log(connectionID, LogLevel.ERROR, "Failed to record why the request was ended.");
                    }
                    if (!args.CaptureSucceeded)
                        return false;
                }
            }
            return !cancellationToken.IsCancellationRequested && _cts?.IsCancellationRequested != true;
        }

        // Revocation is recorded before closing the request, distinguishing it from stop or client loss.
        internal bool EndsWithoutResponse(
            BreakpointWaitStatus decision,
            int connectionID,
            ClientRequest request,
            ClientProcessContext processContext,
            CancellationToken cancellationToken)
        {
            if (decision != BreakpointWaitStatus.Revoked)
                return decision is BreakpointWaitStatus.Cancelled or BreakpointWaitStatus.Stopped;
            _logger.Log(connectionID, LogLevel.INFO, "Revoked breakpoints closed the request without a response.");
            if (!RaiseRequestIntervention(
                    connectionID, request, ResponseIntervention.BreakpointRevoked, processContext, cancellationToken))
                _logger.Log(connectionID, LogLevel.WARN, "The revoked breakpoint could not be recorded in the capture.");
            return true;
        }

        internal async Task<bool> RaiseReceivedWebResponseAsync(
            int connectionID,
            ClientRequest request,
            ServerResponse response,
            CancellationToken cancellationToken,
            ClientProcessContext processContext = null,
            bool responseForwarded = false,
            DateTime? timestamp = null,
            bool proxyGenerated = false,
            bool deferCaptureUntilWrite = false)
        {
            // Cancellation may cut the post-capture script, never recording of an already-forwarded response.
            if (!responseForwarded &&
                (_cts?.IsCancellationRequested == true || cancellationToken.IsCancellationRequested))
            {
                return false;
            }

            var args = new HttpResponseEventArgs
            {
                ConnectionID = connectionID,
                Timestamp = timestamp ?? DateTime.Now,
                Request = request,
                Response = response,
                SendResponse = true,
                ProcessContext = processContext,
                ResponseForwarded = responseForwarded,
                ProxyGenerated = proxyGenerated,
                DeferCaptureUntilWrite = deferCaptureUntilWrite,
            };

            bool observersAccepted = InvokeVetoObservers(
                ReceivedWebResponse,
                args,
                eventArgs => eventArgs.SendResponse);
            args.SendResponse = observersAccepted;
            var policy = WebResponsePolicyAsync;
            bool policyAccepted = policy == null ||
                await policy(args, cancellationToken).ConfigureAwait(false);
            args.SendResponse = observersAccepted && policyAccepted;
            return args.SendResponse &&
                (responseForwarded || _cts?.IsCancellationRequested != true) &&
                !cancellationToken.IsCancellationRequested;
        }

        internal async Task<BreakpointWaitStatus> EvaluateBufferedOriginAsync(
            BreakpointCoordinator coordinator,
            BreakpointFlight matched,
            int connectionId,
            ClientRequest request,
            Uri target,
            ServerResponse response,
            ClientProcessContext processContext,
            EgressProvenance provenance,
            CancellationToken cancellation)
        {
            bool deferCaptureUntilWrite =
                matched != null ||
                request.BreakpointEditEvidence != null;
            if (!await RaiseReceivedWebResponseAsync(
                    connectionId,
                    request,
                    response,
                    cancellation,
                    processContext,
                    deferCaptureUntilWrite: deferCaptureUntilWrite).ConfigureAwait(false))
            {
                _logger.Log(connectionId, LogLevel.WARN, "Server response was aborted.");
                return BreakpointWaitStatus.AbortedByPolicy;
            }
            if (matched == null) return BreakpointWaitStatus.Resumed;
            var decision = await coordinator.PauseAsync(
                matched,
                BreakpointStage.OriginResponse,
                request,
                target,
                cancellation,
                response,
                provenance).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return decision;
        }

        internal void CompleteBufferedOrigin(int connectionId, ClientRequest request,
            ServerResponse response, ClientProcessContext processContext)
        {
            if (TryRegisterStreamedResponseFinalizer(connectionId, request, response, processContext, out var finalizer))
                finalizer.Complete(DateTime.Now, prepareResponse: null, bufferedOriginWritten: true);
        }

        // Capture-only: failures are logged and never interrupt the stream being forwarded.
        internal async Task RaiseWebResponseProgressAsync(
            int connectionID,
            ClientRequest request,
            ServerResponse response,
            CancellationToken cancellationToken,
            ClientProcessContext processContext = null)
        {
            var progress = WebResponseProgressAsync;
            if (progress == null ||
                _cts?.IsCancellationRequested == true ||
                cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await progress(new HttpResponseEventArgs
                {
                    ConnectionID = connectionID,
                    Timestamp = DateTime.Now,
                    Request = request,
                    Response = response,
                    SendResponse = true,
                    ProcessContext = processContext,
                    ResponseForwarded = true,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.Log(connectionID, LogLevel.DEBUG, "Streamed response capture update was canceled.");
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                _logger.Log(connectionID, LogLevel.ERROR, $"Streamed response capture update failed: {ex}");
            }
        }

        private bool InvokeVetoObservers<TEventArgs>(
            EventHandler<TEventArgs> observers,
            TEventArgs args,
            Func<TEventArgs, bool> isAccepted) where TEventArgs : EventArgs
        {
            bool accepted = true;
            if (observers == null)
            {
                return accepted;
            }

            foreach (EventHandler<TEventArgs> observer in observers.GetInvocationList())
            {
                observer(this, args);
                accepted &= isAccepted(args);
            }

            return accepted;
        }

        internal void RaiseConnectionClosed(int connectionID, ClientProcessContext processContext = null)
        {
            _openConnections.TryRemove(connectionID, out _);
            ConnectionClosed?.Invoke(this,
                new ConnectionClosedEventArgs
                {
                    ConnectionID = connectionID,
                    Timestamp = DateTime.Now,
                    ProcessContext = processContext,
                });
        }

        internal void RaiseWebSocketOpened(WebSocketOpenedEventArgs args)
        {
            WebSocketOpened?.Invoke(this, args);
        }

        internal void RaiseWebSocketMessage(WebSocketMessageEventArgs args)
        {
            WebSocketMessage?.Invoke(this, args);
        }

        internal void RaiseWebSocketClosed(WebSocketClosedEventArgs args)
        {
            WebSocketClosed?.Invoke(this, args);
        }
    }
}
