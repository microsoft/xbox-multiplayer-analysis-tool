// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using XMAT.AgentAccess;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Logic.Replay
{
    internal sealed record ManagedReplayPeer(ProcessIdentity Process, ClientProcessInfo Client);

    // User/elevation-scoped broker; grants bind process, control pipe, capture run, and route lifetime.
    internal sealed class ManagedReplayRouteBroker : IAsyncDisposable
    {
        internal const int MaximumControlConnections = 16;

        // Excess streams are refused rather than queued behind relay/handshake capacity.
        internal const int MaximumStreams = 16;
        private const int MaximumPendingStreams = 4;

        internal static readonly TimeSpan NoticeTimeout = TimeSpan.FromSeconds(1);

        private readonly Guid _instanceId;
        private readonly Func<Task<ManagedReplayRouteDescriptor[]>> _listRoutes;
        private readonly Func<Guid, Task<ManagedReplayRouteLease>> _acquireRoute;
        private readonly Func<NamedPipeServerStream, ManagedReplayPeer> _identifyPeer;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly SemaphoreSlim _controlSlots = new(MaximumControlConnections);
        private readonly SemaphoreSlim _dataSlots = new(MaximumStreams + MaximumPendingStreams);
        private readonly object _gate = new();
        private readonly HashSet<Task> _handlers = new();
        private readonly Dictionary<string, Grant> _grants = new(StringComparer.Ordinal);
        private Task _controlAccept;
        private Task _dataAccept;
        private int _streams;
        private int _disposed;

        internal ManagedReplayRouteBroker(
            Guid instanceId, Dispatcher dispatcher, XMAT.Models.CaptureAppModel model = null)
            : this(instanceId, ListOnUi(dispatcher, model), AcquireOnUi(dispatcher, model))
        {
        }

        // Test seams.
        internal ManagedReplayRouteBroker(
            Guid instanceId,
            Func<Task<ManagedReplayRouteDescriptor[]>> listRoutes,
            Func<Guid, Task<ManagedReplayRouteLease>> acquireRoute,
            Func<NamedPipeServerStream, ManagedReplayPeer> identifyPeer = null)
        {
            if (instanceId == Guid.Empty)
            {
                throw new ArgumentException("The route broker needs an application identity.", nameof(instanceId));
            }

            _instanceId = instanceId;
            _listRoutes = listRoutes ?? throw new ArgumentNullException(nameof(listRoutes));
            _acquireRoute = acquireRoute ?? throw new ArgumentNullException(nameof(acquireRoute));
            _identifyPeer = identifyPeer ?? IdentifyPeer;
        }

        internal TimeSpan HandshakeTimeout { get; init; } = ManagedReplayPipeProtocol.HandshakeTimeout;

        // Control timeout matches the period in which the CLI still reads the answer.
        internal TimeSpan ControlTimeout { get; init; } = ManagedReplayRouteClient.ControlTimeout;

        // After response end, drain and discard holder writes only long enough for it to read the response.
        internal TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(10);

        internal TimeProvider RelayClock { get; init; } = TimeProvider.System;

        internal int ActiveStreams => Volatile.Read(ref _streams);

        internal void Start()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_controlAccept != null)
            {
                throw new InvalidOperationException("The managed replay route broker has already started.");
            }

            string controlName = ManagedReplayPipeProtocol.PipeName(_instanceId);
            string dataName = ManagedReplayPipeProtocol.DataPipeName(_instanceId);
            const int dataInstances = MaximumStreams + MaximumPendingStreams;
            NamedPipeServerStream control = AgentLocalPipe.CreateNamedPipe(controlName, MaximumControlConnections);
            NamedPipeServerStream data;
            try
            {
                data = AgentLocalPipe.CreateNamedPipe(dataName, dataInstances);
            }
            catch
            {
                control.Dispose();
                throw;
            }

            _controlAccept = AcceptAsync(control, controlName, MaximumControlConnections, _controlSlots, ServeControlAsync);
            _dataAccept = AcceptAsync(data, dataName, dataInstances, _dataSlots, ServeStreamAsync);
        }

        internal static ManagedReplayPipeResponse RoutesResponse(IEnumerable<ManagedReplayRouteDescriptor> routes) =>
            new(
                ManagedReplayPipeProtocol.Version,
                "routes",
                Routes: routes.Select(route => new ManagedReplayPipeRoute(
                    route.CaptureId, route.RunId, route.ProxyUrl, route.ListenAddress)).ToArray());

        internal static ManagedReplayPipeResponse RouteResponse(ManagedReplayRouteLease lease, string token) =>
            new(
                ManagedReplayPipeProtocol.Version,
                "route",
                lease.CaptureId,
                lease.RunId,
                lease.Proxy.ToString(),
                ListenAddress: lease.ListenAddress.ToString(),
                Token: token);

        // Accept only the same-user/elevation process instance that opened the pipe, not a reused PID.
        internal static ManagedReplayPeer IdentifyPeer(NamedPipeServerStream pipe)
        {
            if (!AgentLocalPipe.TryGetClientProcessId(pipe, out int processId) ||
                !ProcessIdentity.TryGet(processId, out ProcessIdentity process) ||
                !AgentLocalPipe.IsAllowedClientAtSameElevation(pipe) ||
                !ProcessIdentity.TryGet(processId, out ProcessIdentity confirmed) ||
                confirmed != process)
            {
                return null;
            }

            ClientProcessInfo client = ManagedReplayClients.Resolve(
                new WindowsProcessIdentityProvider(),
                processId,
                DateTimeOffset.FromFileTime(process.CreationTime).ToUniversalTime());
            return client.Status == ClientProcessStatus.Local ? new ManagedReplayPeer(process, client) : null;
        }

        private static Func<Task<ManagedReplayRouteDescriptor[]>> ListOnUi(
            Dispatcher dispatcher, XMAT.Models.CaptureAppModel model)
        {
            ArgumentNullException.ThrowIfNull(dispatcher);
            model ??= XMAT.Models.CaptureAppModel.AppModel;
            return () => ApplicationDispatch.RunOnUiAsync(dispatcher, () =>
                Task.FromResult(Controllers(model)
                    .Select(controller => controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route)
                        ? route : null)
                    .Where(route => route != null)
                    .Take(64)
                    .ToArray()));
        }

        private static Func<Guid, Task<ManagedReplayRouteLease>> AcquireOnUi(
            Dispatcher dispatcher, XMAT.Models.CaptureAppModel model)
        {
            ArgumentNullException.ThrowIfNull(dispatcher);
            model ??= XMAT.Models.CaptureAppModel.AppModel;
            return captureId => ApplicationDispatch.RunOnUiAsync(dispatcher, () =>
            {
                foreach (WebServiceDeviceCaptureController controller in Controllers(model))
                {
                    ManagedReplayRouteLease lease = controller.AcquireManagedReplayRoute();
                    if (lease == null)
                    {
                        continue;
                    }

                    if (lease.CaptureId == captureId)
                    {
                        return Task.FromResult(lease);
                    }

                    lease.Dispose();
                }

                return Task.FromResult<ManagedReplayRouteLease>(null);
            });
        }

        private static IEnumerable<WebServiceDeviceCaptureController> Controllers(XMAT.Models.CaptureAppModel model) =>
            model.CaptureDeviceContexts
                .Where(context => !context.IsReadOnly)
                .Select(context => context.CaptureController)
                .OfType<WebServiceDeviceCaptureController>();

        private async Task AcceptAsync(
            NamedPipeServerStream first, string pipeName, int instances, SemaphoreSlim slots,
            Func<NamedPipeServerStream, Task> handle)
        {
            NamedPipeServerStream next = first;
            try
            {
                while (true)
                {
                    await slots.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                    NamedPipeServerStream pipe = next;
                    next = null;
                    try
                    {
                        pipe ??= AgentLocalPipe.CreateNamedPipe(pipeName, instances);
                    }
                    catch
                    {
                        slots.Release();
                        throw;
                    }

                    try
                    {
                        await pipe.WaitForConnectionAsync(_shutdown.Token).ConfigureAwait(false);
                    }
                    catch (IOException) when (!_shutdown.IsCancellationRequested)
                    {
                        pipe.Dispose();
                        slots.Release();
                        continue;
                    }
                    catch
                    {
                        pipe.Dispose();
                        slots.Release();
                        throw;
                    }

                    Track(Task.Run(() => HandleAsync(pipe, slots, handle)));
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR, $"The managed replay route broker stopped serving {pipeName}: {exception.Message}");
            }
            finally
            {
                next?.Dispose();
            }
        }

        private static async Task HandleAsync(
            NamedPipeServerStream pipe, SemaphoreSlim slots, Func<NamedPipeServerStream, Task> handle)
        {
            try
            {
                using (pipe)
                {
                    try
                    {
                        await handle(pipe).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (
                        exception is IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        // The peer went away or the broker is stopping; the connection just ends.
                    }
                    catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                    {
                        PublicUtilities.AppLog(
                            LogLevel.ERROR, $"A managed replay route broker connection failed: {exception}");
                    }
                }
            }
            finally
            {
                slots.Release();
            }
        }

        private void Track(Task handler)
        {
            lock (_gate)
            {
                _handlers.Add(handler);
            }

            _ = ForgetAsync(handler);
        }

        private async Task ForgetAsync(Task handler)
        {
            try
            {
                await handler.ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _handlers.Remove(handler);
                }
            }
        }

        // An acquired route remains held only while its silent control pipe and route both live.
        private async Task ServeControlAsync(NamedPipeServerStream pipe)
        {
            ManagedReplayPeer peer = _identifyPeer(pipe);
            if (peer == null)
            {
                return;
            }

            ManagedReplayPipeRequest request;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
            {
                handshake.CancelAfter(HandshakeTimeout);
                try
                {
                    request = await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeRequest>(pipe, handshake.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is JsonException or ManagedReplayProtocolException)
                {
                    await RefuseAsync(pipe, ManagedReplayRouteClient.InvalidRequestCode).ConfigureAwait(false);
                    return;
                }
            }

            if (request == null)
            {
                await RefuseAsync(pipe, ManagedReplayRouteClient.InvalidRequestCode).ConfigureAwait(false);
                return;
            }

            if (request.Version != ManagedReplayPipeProtocol.Version)
            {
                await RefuseAsync(pipe, ManagedReplayRouteClient.IncompatibleCode).ConfigureAwait(false);
                return;
            }

            if (request.Operation == ManagedReplayPipeProtocol.ListOperation && request.CaptureId == null)
            {
                using CancellationTokenSource exchange = ControlExchange();
                ManagedReplayRouteDescriptor[] routes;
                try
                {
                    routes = await AnswerAsync(_listRoutes(), exchange.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
                {
                    await RefuseAsync(pipe, ManagedReplayRouteClient.UnavailableCode).ConfigureAwait(false);
                    return;
                }
                catch (Exception exception) when (IsUnexpected(exception))
                {
                    await FailAsync(pipe, "list the routes", exception).ConfigureAwait(false);
                    return;
                }

                await ManagedReplayPipeProtocol.WriteAsync(pipe, RoutesResponse(routes ?? []), exchange.Token)
                    .ConfigureAwait(false);
                return;
            }

            if (request.Operation != ManagedReplayPipeProtocol.AcquireOperation ||
                request.CaptureId is not Guid captureId || captureId == Guid.Empty)
            {
                await RefuseAsync(pipe, ManagedReplayRouteClient.InvalidRequestCode).ConfigureAwait(false);
                return;
            }

            string token = ManagedReplayPipeProtocol.NewToken();
            string key = ManagedReplayPipeProtocol.TokenKey(token);
            using (CancellationTokenSource exchange = ControlExchange())
            {
                ManagedReplayRouteLease lease;
                try
                {
                    lease = await AnswerAsync(_acquireRoute(captureId), exchange.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
                {
                    await RefuseAsync(pipe, ManagedReplayRouteClient.UnavailableCode).ConfigureAwait(false);
                    return;
                }
                catch (Exception exception) when (IsUnexpected(exception))
                {
                    await FailAsync(pipe, "acquire a route", exception).ConfigureAwait(false);
                    return;
                }

                if (lease == null)
                {
                    await RefuseAsync(pipe, ManagedReplayRouteClient.NotFoundCode).ConfigureAwait(false);
                    return;
                }

                using (lease)
                {
                    lock (_gate)
                    {
                        _grants.Add(key, new Grant(lease, peer.Process));
                    }

                    try
                    {
                        await ManagedReplayPipeProtocol.WriteAsync(pipe, RouteResponse(lease, token), exchange.Token)
                            .ConfigureAwait(false);
                        exchange.Dispose();
                        await HoldAsync(pipe, lease.CancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            _grants.Remove(key);
                        }
                    }
                }
            }
        }

        // List/acquire share the CLI's read deadline; holding an acquired route has no such deadline.
        private CancellationTokenSource ControlExchange()
        {
            var exchange = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            exchange.CancelAfter(ControlTimeout);
            return exchange;
        }

        // Late answers become unavailable; any late lease is released and late failure observed.
        internal static async Task<T> AnswerAsync<T>(Task<T> answer, CancellationToken exchange) where T : class
        {
            try
            {
                return await answer.WaitAsync(exchange).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _ = answer.ContinueWith(
                    static dropped =>
                    {
                        if (dropped.IsCompletedSuccessfully)
                        {
                            (dropped.Result as IDisposable)?.Dispose();
                        }
                        else
                        {
                            _ = dropped.Exception;
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw;
            }
        }

        // Route end is reported; broker stop simply closes the control pipe.
        private async Task HoldAsync(Stream pipe, CancellationToken routeEnded)
        {
            using (var hold = CancellationTokenSource.CreateLinkedTokenSource(routeEnded, _shutdown.Token))
            {
                try
                {
                    _ = await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeRequest>(pipe, hold.Token)
                        .ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (hold.IsCancellationRequested)
                {
                    // The route ended or the broker is stopping; only a route end is reported below.
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or JsonException)
                {
                    return;
                }
            }

            if (!_shutdown.IsCancellationRequested)
            {
                using var notice = new CancellationTokenSource(NoticeTimeout);
                await ManagedReplayPipeProtocol.WriteAsync(
                    pipe, new ManagedReplayPipeResponse(ManagedReplayPipeProtocol.Version, "invalidated"), notice.Token)
                    .ConfigureAwait(false);
            }
        }

        private async Task ServeStreamAsync(NamedPipeServerStream pipe)
        {
            ManagedReplayPeer peer = _identifyPeer(pipe);
            if (peer == null)
            {
                return;
            }

            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
            {
                handshake.CancelAfter(HandshakeTimeout);
                ManagedReplayStreamRequest request;
                try
                {
                    request = await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayStreamRequest>(
                        pipe, handshake.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is JsonException or ManagedReplayProtocolException)
                {
                    await RefuseAsync(pipe, ManagedReplayRouteClient.InvalidRequestCode).ConfigureAwait(false);
                    return;
                }

                string refusal = Admit(request, peer, out ManagedReplayRouteLease lease, out ManagedReplayHop hop);
                if (refusal != null)
                {
                    await RefuseAsync(pipe, refusal).ConfigureAwait(false);
                    return;
                }

                try
                {
                    ManagedReplayStream stream;
                    try
                    {
                        stream = await lease.OpenStreamAsync(hop, peer.Client, handshake.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (handshake.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (ManagedReplayRouteException exception)
                    {
                        await RefuseAsync(pipe, exception.Code).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception exception) when (IsUnexpected(exception))
                    {
                        await FailAsync(pipe, "open a connection", exception).ConfigureAwait(false);
                        return;
                    }

                    using (stream)
                    {
                        await ManagedReplayPipeProtocol.WriteAsync(
                            pipe,
                            new ManagedReplayPipeResponse(
                                ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.StreamOperation),
                            handshake.Token).ConfigureAwait(false);
                        handshake.Dispose();
                        await RelayAsync(pipe, stream, lease.CancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _streams);
                }
            }
        }

        // Authorize token, process instance, capture run, hop shape, and stream capacity together.
        private string Admit(
            ManagedReplayStreamRequest request, ManagedReplayPeer peer, out ManagedReplayRouteLease lease,
            out ManagedReplayHop hop)
        {
            lease = null;
            hop = null;
            if (request == null)
            {
                return ManagedReplayRouteClient.InvalidRequestCode;
            }

            if (request.Version != ManagedReplayPipeProtocol.Version)
            {
                return ManagedReplayRouteClient.IncompatibleCode;
            }

            if (request.Operation != ManagedReplayPipeProtocol.StreamOperation ||
                !ManagedReplayPipeProtocol.IsToken(request.Token) ||
                !TryReadHop(request, out hop))
            {
                return ManagedReplayRouteClient.InvalidRequestCode;
            }

            string key = ManagedReplayPipeProtocol.TokenKey(request.Token);
            Grant grant;
            lock (_gate)
            {
                _ = _grants.TryGetValue(key, out grant);
            }

            if (grant == null || grant.Process != peer.Process ||
                grant.Lease.CaptureId != request.CaptureId || grant.Lease.RunId != request.RunId)
            {
                hop = null;
                return ReplayOperation.ManagedRouteClosedCode;
            }

            if (Interlocked.Increment(ref _streams) > MaximumStreams)
            {
                Interlocked.Decrement(ref _streams);
                hop = null;
                return ReplayOperation.ManagedRouteBusyCode;
            }

            lease = grant.Lease;
            return null;
        }

        private static bool TryReadHop(ManagedReplayStreamRequest request, out ManagedReplayHop hop)
        {
            hop = null;
            if (request.Method == null || !Uri.TryCreate(request.Origin, UriKind.Absolute, out Uri origin))
            {
                return false;
            }

            ManagedReplayHop candidate;
            try
            {
                candidate = new ManagedReplayHop(request.Method, origin, request.SendId, request.Hop);
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (!string.Equals(candidate.Origin.ToString(), request.Origin, StringComparison.Ordinal))
            {
                return false;
            }

            hop = candidate;
            return true;
        }

        // Route-end notice and response-end drain use independent fixed deadlines; the first expiry ends the relay.
        private async Task RelayAsync(Stream pipe, ManagedReplayStream stream, CancellationToken routeEnded)
        {
            using var notice = new CancellationTokenSource(Timeout.InfiniteTimeSpan, RelayClock);
            using var drain = new CancellationTokenSource(Timeout.InfiniteTimeSpan, RelayClock);
            using var relay = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, notice.Token, drain.Token);
            using CancellationTokenRegistration ended = routeEnded.UnsafeRegister(
                static state => ((CancellationTokenSource)state).CancelAfter(NoticeTimeout), notice);
            Task requests = PumpRequestsAsync(pipe, stream, relay);
            try
            {
                await PumpResponsesAsync(pipe, stream, routeEnded, relay.Token).ConfigureAwait(false);
            }
            finally
            {
                drain.CancelAfter(DrainTimeout);
                await requests.ConfigureAwait(false);
            }
        }

        // After capture stops reading, discard holder bytes so its write side cannot block.
        private static async Task PumpRequestsAsync(Stream pipe, ManagedReplayStream stream, CancellationTokenSource relay)
        {
            byte[] buffer = new byte[ManagedReplayPipeProtocol.MaximumDataBytes];
            bool forwarding = true;
            try
            {
                while (true)
                {
                    int read = await pipe.ReadAsync(buffer, relay.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }

                    if (!forwarding)
                    {
                        continue;
                    }

                    try
                    {
                        await stream.WriteAsync(buffer.AsMemory(0, read), relay.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                    {
                        forwarding = false;
                    }
                }
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // The pipe or the relay ended; cancelling the relay below ends the responses too.
            }
            finally
            {
                relay.Cancel();
            }
        }

        // Frame refusal before bytes and termination last; any failed frame ends output.
        private async Task PumpResponsesAsync(
            Stream pipe, ManagedReplayStream stream, CancellationToken routeEnded, CancellationToken relay)
        {
            byte[] frame = new byte[ManagedReplayPipeProtocol.FrameHeaderBytes + ManagedReplayPipeProtocol.MaximumDataBytes];
            bool refused = false;
            try
            {
                while (true)
                {
                    int read;
                    try
                    {
                        read = await stream.ReadAsync(frame.AsMemory(ManagedReplayPipeProtocol.FrameHeaderBytes), relay)
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                    {
                        if (!_shutdown.IsCancellationRequested && relay.IsCancellationRequested)
                        {
                            return;
                        }

                        if (_shutdown.IsCancellationRequested)
                        {
                            using var notice = new CancellationTokenSource(NoticeTimeout);
                            await FinishAsync(pipe, stream, refused, ManagedReplayPipeProtocol.ClosedFrame, notice.Token)
                                .ConfigureAwait(false);
                            return;
                        }

                        byte end = routeEnded.IsCancellationRequested
                            ? ManagedReplayPipeProtocol.ClosedFrame
                            : ManagedReplayPipeProtocol.AbortedFrame;
                        await FinishAsync(pipe, stream, refused, end, relay).ConfigureAwait(false);
                        return;
                    }

                    if (read == 0)
                    {
                        await FinishAsync(pipe, stream, refused, ManagedReplayPipeProtocol.EndFrame, relay)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (!refused && stream.Refusal is ManagedReplayRefusal refusal)
                    {
                        await pipe.WriteAsync(ManagedReplayPipeProtocol.OutcomeFrameOf(refusal), relay).ConfigureAwait(false);
                        refused = true;
                    }

                    frame[0] = ManagedReplayPipeProtocol.DataFrame;
                    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), read);
                    await pipe.WriteAsync(frame.AsMemory(0, ManagedReplayPipeProtocol.FrameHeaderBytes + read), relay)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // The pipe failed or the relay ended; no further frame can reach the process.
            }
        }

        private static async Task FinishAsync(
            Stream pipe, ManagedReplayStream stream, bool refused, byte end, CancellationToken cancellationToken)
        {
            if (!refused && stream.Refusal is ManagedReplayRefusal refusal)
            {
                await pipe.WriteAsync(ManagedReplayPipeProtocol.OutcomeFrameOf(refusal), cancellationToken)
                    .ConfigureAwait(false);
            }

            await pipe.WriteAsync(ManagedReplayPipeProtocol.Frame(end, default), cancellationToken).ConfigureAwait(false);
        }

        private async Task RefuseAsync(Stream pipe, string code)
        {
            using var notice = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            notice.CancelAfter(NoticeTimeout);
            await ManagedReplayPipeProtocol.WriteAsync(
                pipe, new ManagedReplayPipeResponse(ManagedReplayPipeProtocol.Version, "error", Code: code), notice.Token)
                .ConfigureAwait(false);
        }

        private Task FailAsync(Stream pipe, string operation, Exception exception)
        {
            PublicUtilities.AppLog(
                LogLevel.ERROR, $"The managed replay route broker could not {operation}: {exception}");
            return RefuseAsync(pipe, ManagedReplayRouteClient.FailedCode);
        }

        private bool IsUnexpected(Exception exception) =>
            !ExceptionUtilities.IsFatal(exception) &&
            exception is not (IOException or ObjectDisposedException) &&
            !(exception is OperationCanceledException && _shutdown.IsCancellationRequested);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _shutdown.Cancel();
            using (_shutdown)
            using (_dataSlots)
            using (_controlSlots)
            {
                try
                {
                    await Task.WhenAll(new[] { _controlAccept, _dataAccept }.Where(task => task != null))
                        .ConfigureAwait(false);
                }
                finally
                {
                    Task[] handlers;
                    lock (_gate)
                    {
                        handlers = _handlers.ToArray();
                    }

                    await Task.WhenAll(handlers).ConfigureAwait(false);
                }
            }
        }

        private sealed record Grant(ManagedReplayRouteLease Lease, ProcessIdentity Process);
    }
}
