// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using XMAT.Operations.Processes;

namespace XMAT.WebServiceCapture.Proxy
{
    internal sealed class Http3ListenerFactory : IMultiplexedConnectionListenerFactory, IConnectionListenerFactorySelector
    {
        private readonly IMultiplexedConnectionListenerFactory _inner;
        private readonly Logger _logger;

        internal Http3ListenerFactory(IMultiplexedConnectionListenerFactory inner, Logger logger)
        {
            _inner = inner;
            _logger = logger;
        }

        public bool CanBind(EndPoint endpoint) =>
            _inner is not IConnectionListenerFactorySelector selector || selector.CanBind(endpoint);

        public async ValueTask<IMultiplexedConnectionListener> BindAsync(
            EndPoint endpoint, IFeatureCollection features = null, CancellationToken cancellationToken = default)
        {
            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return await _inner.BindAsync(endpoint, features, cancellationToken).ConfigureAwait(false);
                }
                catch (AddressInUseException) when (attempt < 9)
                {
                    _logger.Log(0, LogLevel.DEBUG, $"Native HTTP/3 endpoint {endpoint} is still in use; retrying binding ({attempt + 1}/9).");
                    await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    // QUIC terminates at the public UDP endpoint, not inside a TCP CONNECT tunnel.
    // The resulting requests use the same capture application as intercepted HTTP/2.
    internal sealed class Http3ProxyApplication
    {
        private readonly WebServiceProxy _proxy;
        private readonly RequestDelegate _application;
        private readonly Logger _logger;
        private readonly CancellationToken _stoppingToken;
        private readonly ConcurrentDictionary<string, Connection> _connections = new();
        private sealed record TlsServerName(string Host);

        internal Http3ProxyApplication(
            WebServiceProxy proxy,
            RequestDelegate application,
            Logger logger,
            CancellationToken stoppingToken)
        {
            _proxy = proxy;
            _application = application;
            _logger = logger;
            _stoppingToken = stoppingToken;
        }

        internal void ConfigureListener(ListenOptions listener, Func<string, X509Certificate2> certificateSelector)
        {
            listener.Protocols = HttpProtocols.Http3;
            listener.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = context =>
                {
                    string host = context.ClientHelloInfo.ServerName;
                    X509Certificate2 certificate = certificateSelector(host);
                    context.Connection.Features.Set(new TlsServerName(host));
                    return ValueTask.FromResult(new SslServerAuthenticationOptions { ServerCertificate = certificate });
                }
            });
            ((IMultiplexedConnectionBuilder)listener).Use(next => context => AcceptConnectionAsync(context, next));
        }

        private async Task AcceptConnectionAsync(MultiplexedConnectionContext context, MultiplexedConnectionDelegate next)
        {
            int connectionId = _proxy.GetNextConnectionID();
            var clock = _proxy.ProcessResolver.Clock;
            var process = new ClientProcessContext(
                _proxy.RunId, connectionId, context.RemoteEndPoint as IPEndPoint,
                context.LocalEndPoint as IPEndPoint, clock.UtcNow, clock.Timestamp);
            // The process resolver correlates TCP endpoints; it cannot identify a QUIC owner.
            process.Publish(new ClientProcessInfo(string.Empty, 0, null, ClientProcessStatus.Unresolved));
            if (_stoppingToken.IsCancellationRequested ||
                !_proxy.RaiseReceivedInitialConnection(connectionId, context.RemoteEndPoint?.ToString() ?? "unknown", process))
            {
                context.Abort(new ConnectionAbortedException("Native HTTP/3 connection rejected."));
                return;
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken, context.ConnectionClosed);
            using var stopRegistration = _stoppingToken.Register(() =>
                context.Abort(new ConnectionAbortedException("Proxy capture stopped.")));
            var connection = new Connection(_proxy, context, connectionId, process, _logger, cancellation.Token);
            try
            {
                if (!_connections.TryAdd(context.ConnectionId, connection))
                    throw new InvalidOperationException("The native HTTP/3 connection is already registered.");
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                using (connection)
                {
                    _connections.TryRemove(context.ConnectionId, out _);
                }
                _proxy.RaiseConnectionClosed(connectionId, process);
            }
        }

        internal async Task InvokeAsync(HttpContext context)
        {
            if (!_connections.TryGetValue(context.Connection.Id, out Connection connection))
            {
                _logger.Log(0, LogLevel.ERROR, "Native HTTP/3 request has no registered QUIC connection.");
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, connection.Cancellation);
            try
            {
                InterceptedTunnelContext tunnel = await connection.GetTunnelAsync(context, cancellation.Token).ConfigureAwait(false);
                if (tunnel == null)
                    return;
                context.Features.Set(tunnel);
                context.Response.OnStarting(() =>
                {
                    // An origin's alternate endpoint must not send later requests around XMAT.
                    context.Response.Headers.Remove("Alt-Svc");
                    return Task.CompletedTask;
                });
                await _application(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                _logger.Log(connection.Id, LogLevel.DEBUG, "Native HTTP/3 request canceled during shutdown or client disconnect.");
                context.Abort();
            }
        }

        private sealed class Connection : IDisposable
        {
            private readonly WebServiceProxy _proxy;
            private readonly MultiplexedConnectionContext _connection;
            private readonly ClientProcessContext _process;
            private readonly Logger _logger;
            private readonly SemaphoreSlim _initialization = new(1, 1);
            private InterceptedTunnelContext _tunnel;
            private Guid? _sslRegistration;
            private volatile bool _rejected;

            internal Connection(WebServiceProxy proxy, MultiplexedConnectionContext connection, int id,
                ClientProcessContext process, Logger logger, CancellationToken cancellation)
            {
                _proxy = proxy;
                _connection = connection;
                _process = process;
                _logger = logger;
                Id = id;
                Cancellation = cancellation;
            }

            internal int Id { get; }
            internal CancellationToken Cancellation { get; }

            internal async Task<InterceptedTunnelContext> GetTunnelAsync(HttpContext context, CancellationToken cancellationToken)
            {
                await _initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_rejected)
                    {
                        context.Abort();
                        return null;
                    }
                    string sni = _connection.Features.Get<TlsServerName>()?.Host;
                    int port = context.Request.Host.Port ?? 443;
                    if (!HostAuthority.TryNormalizeHost(context.Request.Host.Host, out string host) ||
                        !HostAuthority.TryNormalizeHost(sni, out string tlsHost) ||
                        !string.Equals(host, tlsHost, StringComparison.OrdinalIgnoreCase) ||
                        port is < 1 or > 65535 ||
                        (_tunnel != null && _tunnel.ConnectRequest.Port != port))
                    {
                        _logger.Log(Id, LogLevel.WARN, "Native HTTP/3 authority does not match the connection's TLS host and origin port.");
                        context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                        return null;
                    }
                    if (_proxy.BypassList?.IsBypassed(host) == true)
                    {
                        Reject();
                        return null;
                    }
                    if (_tunnel != null)
                        return _tunnel;

                    var request = new ClientRequest
                    {
                        RequestNumber = _proxy.GetNextRequestID(),
                        Version = "HTTP/3",
                        Method = "CONNECT",
                        Scheme = "https",
                        Host = host,
                        Port = port,
                        Path = context.Request.Host.ToString()
                    };
                    string clientIp = (_connection.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                    _sslRegistration = _proxy.TrackSslConnection(Id, clientIp, request, Reject, Cancellation);
                    bool initialized = false;
                    try
                    {
                        if (!await _proxy.RaiseReceivedSslConnectionRequestAsync(
                            Id, clientIp, request, cancellationToken, _process).ConfigureAwait(false))
                            return null;
                        _proxy.RaiseCompletedSslConnectionRequest(Id, request, _process);
                        _tunnel = new InterceptedTunnelContext(Id, request, _process);
                        initialized = true;
                        return _tunnel;
                    }
                    finally
                    {
                        if (!initialized)
                            Reject();
                    }
                }
                finally
                {
                    _initialization.Release();
                }
            }

            private void Reject()
            {
                _rejected = true;
                _logger.Log(Id, LogLevel.WARN, "Native HTTP/3 TLS connection rejected by proxy policy.");
                _connection.Abort(new ConnectionAbortedException("Native HTTP/3 TLS connection rejected by proxy policy."));
            }

            public void Dispose()
            {
                if (_sslRegistration.HasValue)
                    _proxy.UntrackSslConnection(_sslRegistration.Value);
                _initialization.Dispose();
            }
        }
    }
}
