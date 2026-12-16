// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using XMAT.AgentAccess;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;

namespace XMAT.Logic.Replay
{
    internal sealed class ManagedReplayRouteBroker : IAsyncDisposable
    {
        private const int MaximumConnections = 16;
        private readonly Guid _instanceId;
        private readonly Dispatcher _dispatcher;
        private readonly XMAT.Models.CaptureAppModel _model;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly SemaphoreSlim _connections = new(MaximumConnections);
        private readonly object _gate = new();
        private readonly HashSet<Task> _handlers = new();
        private Task _acceptTask;
        private int _disposed;

        internal ManagedReplayRouteBroker(
            Guid instanceId, Dispatcher dispatcher, XMAT.Models.CaptureAppModel model = null)
        {
            if (instanceId == Guid.Empty)
            {
                throw new ArgumentException("The route broker needs an application identity.", nameof(instanceId));
            }

            _instanceId = instanceId;
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _model = model ?? XMAT.Models.CaptureAppModel.AppModel;
        }

        internal static string PipeName(Guid instanceId) => ManagedReplayPipeProtocol.PipeName(instanceId);

        internal void Start()
        {
            if (_acceptTask != null)
            {
                throw new InvalidOperationException("The managed replay route broker has already started.");
            }

            NamedPipeServerStream first = AgentLocalPipe.CreateNamedPipe(PipeName(_instanceId), MaximumConnections);
            _acceptTask = AcceptAsync(first);
        }

        private async Task AcceptAsync(NamedPipeServerStream first)
        {
            NamedPipeServerStream next = first;
            try
            {
                while (!_shutdown.IsCancellationRequested)
                {
                    await _connections.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                    NamedPipeServerStream pipe = next ?? AgentLocalPipe.CreateNamedPipe(PipeName(_instanceId), MaximumConnections);
                    next = null;
                    try
                    {
                        await pipe.WaitForConnectionAsync(_shutdown.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        pipe.Dispose();
                        _connections.Release();
                        throw;
                    }

                    Task handler = HandleAsync(pipe, _shutdown.Token);
                    lock (_gate)
                    {
                        _handlers.Add(handler);
                    }

                    _ = RemoveHandlerAsync(handler);
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                // Shutdown ends the accept loop.
            }
            catch
            {
                next?.Dispose();
                throw;
            }

            next?.Dispose();
        }

        private async Task RemoveHandlerAsync(Task handler)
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

        internal static ManagedReplayPipeResponse RoutesResponse(IEnumerable<ManagedReplayRouteDescriptor> routes) =>
            new("routes", Routes: routes.Select(route => new ManagedReplayPipeRoute(
                route.CaptureId, route.RunId, route.ProxyUrl, route.ListenAddress)).ToArray());

        internal static ManagedReplayPipeResponse RouteResponse(ManagedReplayRouteLease lease) =>
            new("route", lease.CaptureId, lease.RunId, lease.Proxy.ToString(),
                ListenAddress: lease.ListenAddress.ToString());

        private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
        {
            using (pipe)
            {
                try
                {
                    if (!AgentLocalPipe.IsAllowedClientAtSameElevation(pipe))
                    {
                        return;
                    }

                    ManagedReplayPipeRequest request = await ManagedReplayPipeProtocol.ReadRequestAsync(
                        pipe, cancellationToken).ConfigureAwait(false);
                    if (request?.Operation == "list" && request.CaptureId == null)
                    {
                        ManagedReplayRouteDescriptor[] routes = await ListRoutesAsync().ConfigureAwait(false);
                        await ManagedReplayPipeProtocol.WriteAsync(pipe, RoutesResponse(routes), cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (request?.Operation != "acquire" || request.CaptureId is not Guid captureId ||
                        captureId == Guid.Empty)
                    {
                        await ManagedReplayPipeProtocol.WriteAsync(
                            pipe, new ManagedReplayPipeResponse("error", Code: "replay.route-broker-invalid-request"),
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    ManagedReplayRouteLease lease = await AcquireRouteAsync(captureId).ConfigureAwait(false);
                    if (lease == null)
                    {
                        await ManagedReplayPipeProtocol.WriteAsync(
                            pipe, new ManagedReplayPipeResponse("error", Code: "replay.managed-route-not-found"),
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    using (lease)
                    {
                        await ManagedReplayPipeProtocol.WriteAsync(pipe, RouteResponse(lease), cancellationToken)
                            .ConfigureAwait(false);
                        await HoldLeaseAsync(pipe, lease.CancellationToken, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or
                    OperationCanceledException or JsonException or UnauthorizedAccessException)
                {
                    // The client left, was refused or sent a malformed request, or the broker stopped.
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    if (pipe.IsConnected)
                    {
                        try
                        {
                            await ManagedReplayPipeProtocol.WriteAsync(
                                pipe,
                                new ManagedReplayPipeResponse("error", Code: "replay.route-broker-failed"),
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception writeException) when (writeException is IOException or ObjectDisposedException or
                            OperationCanceledException)
                        {
                            // The client cannot be told; closing the pipe ends its request.
                        }
                    }
                }
                finally
                {
                    _connections.Release();
                }
            }
        }

        private async Task HoldLeaseAsync(
            NamedPipeServerStream pipe, CancellationToken routeInvalidated, CancellationToken serverStopping)
        {
            using var disconnectCancellation = new CancellationTokenSource();
            Task disconnected = ManagedReplayPipeProtocol.ReadRequestAsync(pipe, disconnectCancellation.Token);
            Task invalidated = Task.Delay(Timeout.InfiniteTimeSpan, routeInvalidated);
            Task stopped = Task.Delay(Timeout.InfiniteTimeSpan, serverStopping);
            Task completed = await Task.WhenAny(disconnected, invalidated, stopped).ConfigureAwait(false);
            if (completed == disconnected)
            {
                try
                {
                    await disconnected.ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or JsonException)
                {
                    // Any end of the client's stream releases the lease.
                }
            }
            else if (completed == invalidated && !serverStopping.IsCancellationRequested && pipe.IsConnected)
            {
                await ManagedReplayPipeProtocol.WriteAsync(
                    pipe, new ManagedReplayPipeResponse("invalidated"), CancellationToken.None).ConfigureAwait(false);
            }

            disconnectCancellation.Cancel();
            try
            {
                await disconnected.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or
                OperationCanceledException or JsonException)
            {
                // The disconnect read only needs to have ended; the lease is released either way.
            }
        }

        private Task<ManagedReplayRouteDescriptor[]> ListRoutesAsync() =>
            ApplicationDispatch.RunOnUiAsync(_dispatcher, () =>
                Task.FromResult(_model.CaptureDeviceContexts
                    .Where(context => !context.IsReadOnly)
                    .Select(context => context.CaptureController)
                    .OfType<WebServiceDeviceCaptureController>()
                    .Select(controller => controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route)
                        ? route : null)
                    .Where(route => route != null)
                    .Take(64)
                    .ToArray()));

        private Task<ManagedReplayRouteLease> AcquireRouteAsync(Guid captureId) =>
            ApplicationDispatch.RunOnUiAsync(_dispatcher, () =>
            {
                foreach (var controller in _model.CaptureDeviceContexts
                    .Where(context => !context.IsReadOnly)
                    .Select(context => context.CaptureController)
                    .OfType<WebServiceDeviceCaptureController>())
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

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _shutdown.Cancel();
            if (_acceptTask != null)
            {
                await _acceptTask.ConfigureAwait(false);
            }

            Task[] handlers;
            lock (_gate)
            {
                handlers = _handlers.ToArray();
            }

            await Task.WhenAll(handlers).ConfigureAwait(false);
            _connections.Dispose();
            _shutdown.Dispose();
        }
    }
}
