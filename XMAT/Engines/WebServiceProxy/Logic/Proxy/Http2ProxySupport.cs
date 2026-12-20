// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture.Proxy
{
    internal sealed class RawHttp1RequestMismatchException : IOException
    {
    }

    internal sealed class RawHttp1RequestBufferBudgetException : IOException
    {
    }

    /// <summary>
    /// Converts Kestrel's protocol-neutral request representation into the
    /// request model used by capture events, scripts, and persisted sessions.
    /// </summary>
    internal static class AspNetCoreRequestAdapter
    {
        internal static RawHttp1RequestObservation
            ConsumeObservedRequest(HttpContext context, RawHttp1RequestRegistry rawHttp1Requests, int connectionId)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(rawHttp1Requests);
            RawHttp1RequestObservation observation = null;
            if ((context.Request.Protocol is "HTTP/1.0" or "HTTP/1.1") &&
                !rawHttp1Requests.TryConsume(
                    context,
                    connectionId,
                    out observation,
                    out RawHttp1RequestObservationFailure failure))
            {
                if (failure == RawHttp1RequestObservationFailure.BufferBudgetExhausted)
                {
                    throw new RawHttp1RequestBufferBudgetException();
                }
                throw new RawHttp1RequestMismatchException();
            }
            return observation;
        }

        internal static async Task<ClientRequest> CreateAsync(
            HttpContext context,
            int requestNumber,
            CancellationToken cancellationToken,
            ProxyRequestReadPolicy policy = null,
            ProxyRequestBufferBudget bufferBudget = null)
        {
            ArgumentNullException.ThrowIfNull(context);
            policy ??= ProxyRequestReadPolicy.Default;
            bufferBudget ??= ProxyRequestBufferBudget.Shared;
            policy.Validate();

            var request = context.Request;
            if (request.ContentLength > policy.MaxBodyBytes)
            {
                throw new ProxyRequestBodyReadException(
                    ProxyRequestBodyReadFailure.BodyTooLarge);
            }

            var result = new ClientRequest
            {
                RequestNumber = requestNumber,
                Version = request.Protocol,
                StreamId = context.Features.Get<IHttp2StreamIdFeature>()?.StreamId,
                Scheme = request.Scheme,
                // Kestrel keeps IPv6 brackets; capture and policy use the bracket-free IP literal
                // and the DNS spelling the client sent.
                Host = HostAuthority.TryNormalizeHost(request.Host.Host, out string host) ? host : request.Host.Host,
                Port = request.Host.Port ?? GetDefaultPort(request.Scheme),
                Method = request.Method,
                Path = request.PathBase + request.Path + request.QueryString
            };

            foreach (var header in request.Headers)
            {
                if (header.Key.Equals("Expect", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (string value in header.Value)
                {
                    string storedValue = StoredHeaderValue(header.Key, value);
                    if (storedValue == null)
                        continue;

                    if (ProxyHeaderUtilities.IsContentHeader(header.Key))
                        result.ContentHeaders.Add(header.Key, storedValue);
                    else
                        result.Headers.Add(header.Key, storedValue);
                }
            }

            result.BodyBytes = await ReadBodyAsync(
                request.Body,
                result,
                policy,
                bufferBudget,
                cancellationToken).ConfigureAwait(false);

            // Chunked HTTP/1.1 or HTTP/2 without content-length: forward it without a length too.
            result.UnknownLengthBody = request.ContentLength == null &&
                (result.BodyBytes.Length != 0 ||
                 request.Headers.TransferEncoding.ToString().Contains("chunked", StringComparison.OrdinalIgnoreCase));

            return result;
        }

        private static async Task<byte[]> ReadBodyAsync(
            Stream source,
            ClientRequest request,
            ProxyRequestReadPolicy policy,
            ProxyRequestBufferBudget bufferBudget,
            CancellationToken cancellationToken)
        {
            const int BufferSize = 16 * 1024;
            using ProxyRequestBufferLease lease = bufferBudget.CreateLease();
            using var totalDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            totalDeadline.CancelAfter(policy.BodyTotalTimeout);
            using var body = new MemoryStream();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                long retainedHeaders = InitialProxyRequestReader.EstimateRetainedRequestBytes(request);
                if (!lease.TryEnsure(checked(retainedHeaders + buffer.Length)))
                {
                    throw new ProxyRequestBodyReadException(
                        ProxyRequestBodyReadFailure.BufferExhausted);
                }

                while (true)
                {
                    using var inactivityDeadline =
                        CancellationTokenSource.CreateLinkedTokenSource(totalDeadline.Token);
                    inactivityDeadline.CancelAfter(policy.BodyInactivityTimeout);

                    int read;
                    try
                    {
                        read = await source.ReadAsync(
                            buffer.AsMemory(0, BufferSize),
                            inactivityDeadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new ProxyRequestBodyReadException(
                            totalDeadline.IsCancellationRequested
                                ? ProxyRequestBodyReadFailure.TotalTimeout
                                : ProxyRequestBodyReadFailure.InactivityTimeout);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (totalDeadline.IsCancellationRequested)
                    {
                        throw new ProxyRequestBodyReadException(
                            ProxyRequestBodyReadFailure.TotalTimeout);
                    }
                    if (read == 0)
                    {
                        break;
                    }

                    long nextLength = checked(body.Length + read);
                    if (nextLength > policy.MaxBodyBytes)
                    {
                        throw new ProxyRequestBodyReadException(
                            ProxyRequestBodyReadFailure.BodyTooLarge);
                    }

                    long reservation = checked(retainedHeaders + buffer.Length + (nextLength * 3));
                    if (!lease.TryEnsure(reservation))
                    {
                        throw new ProxyRequestBodyReadException(
                            ProxyRequestBodyReadFailure.BufferExhausted);
                    }

                    body.Write(buffer, 0, read);
                }

                return body.ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // Kestrel already removed the final chunked coding from request.Body,
        // so drop it from the stored header too; other codings stay as sent.
        private static string StoredHeaderValue(string key, string value)
        {
            if (!string.Equals(key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                return value;

            int separator = value.LastIndexOf(',');
            if (!string.Equals(value[(separator + 1)..].Trim(), "chunked", StringComparison.OrdinalIgnoreCase))
                return value;

            string remaining = separator < 0
                ? string.Empty
                : value[..separator].TrimEnd(' ', '\t', ',');
            return remaining.Length == 0 ? null : remaining;
        }

        private static int GetDefaultPort(string scheme)
        {
            return string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? 443
                : 80;
        }
    }

    /// <summary>
    /// Builds the origin request independently of the protocol used by the client.
    /// </summary>
    internal static class ProxyHttpRequestFactory
    {
        internal static HttpRequestMessage Create(
            ClientRequest request,
            Uri uri,
            IEnumerable<string> observedConnectionHeaderNames = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(uri);

            bool http3 = request.Version == "HTTP/3" && uri.Scheme == Uri.UriSchemeHttps;
            var message = new HttpRequestMessage
            {
                Method = new HttpMethod(request.Method),
                RequestUri = uri,
                Version = http3 ? HttpVersion.Version30 : HttpVersion.Version20,
                VersionPolicy = http3
                    ? HttpVersionPolicy.RequestVersionExact
                    : HttpVersionPolicy.RequestVersionOrLower,
                Content = CreateContent(
                    request.BodyBytes ?? Array.Empty<byte>(),
                    knownLength: !request.UnknownLengthBody)
            };

            ISet<string> connectionHeaderNames =
                ProxyHeaderUtilities.GetConnectionHeaderNames(request.Headers, observedConnectionHeaderNames);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                if (!ProxyHeaderUtilities.IsHopByHopHeader(header.Key, connectionHeaderNames))
                    message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.ContentHeaders)
            {
                // Content calculates the length from the potentially
                // script-modified body, so never forward a stale client value.
                if (!ProxyHeaderUtilities.IsHopByHopHeader(header.Key, connectionHeaderNames) &&
                    !string.Equals(
                        header.Key,
                        "Content-Length",
                        StringComparison.OrdinalIgnoreCase))
                {
                    message.Content.Headers.TryAddWithoutValidation(
                        header.Key,
                        header.Value);
                }
            }
            return message;
        }

        // The content that Create gives the proxy's HTTP/2-capable forwarding and replay's Parsed sends, and that replay gives
        // a redirect that keeps the body: a complete buffered body that HttpClient may send duplex, and send again. A body
        // the client sent without a length (knownLength false) is forwarded without one.
        internal static HttpContent CreateContent(byte[] body, bool knownLength = true) =>
            new BufferedRequestContent(body, knownLength);
    }

    // ByteArrayContent disables duplex HTTP/2 sending. An origin that
    // responds while reading can then exhaust its response window before the
    // upload finishes. Custom content allows HttpClient to drain both directions,
    // while XMAT still captures and edits complete buffered bodies. A body the
    // client sent without a length is forwarded the same way (chunked on HTTP/1.1).
    internal sealed class BufferedRequestContent(byte[] body, bool knownLength = true) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = knownLength ? body.Length : 0;
            return knownLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(
            Stream stream, TransportContext context, CancellationToken cancellationToken) =>
            stream.WriteAsync(body, cancellationToken).AsTask();
    }

    /// <summary>
    /// Associates an intercepted loopback connection with the original client
    /// connection and CONNECT request that created it.
    /// </summary>
    internal sealed class InterceptedTunnelContext
    {
        internal InterceptedTunnelContext(
            int connectionId,
            ClientRequest connectRequest,
            ClientProcessContext processContext = null,
            bool requiresConnectAuthority = false)
        {
            ConnectionId = connectionId;
            ConnectRequest = connectRequest ??
                throw new ArgumentNullException(nameof(connectRequest));
            ProcessContext = processContext;
            RequiresConnectAuthority = requiresConnectAuthority;
        }

        internal int ConnectionId { get; }
        internal ClientRequest ConnectRequest { get; }
        internal ClientProcessContext ProcessContext { get; }
        internal bool RequiresConnectAuthority { get; }
        private int _tlsCompleted;
        private int _cleartextEstablished;

        internal bool TryMarkTlsCompleted()
        {
            // Certificate selection can be entered concurrently; publish the
            // completion event exactly once for the original CONNECT request.
            return Interlocked.Exchange(ref _tlsCompleted, 1) == 0;
        }

        internal bool TryMarkCleartextEstablished()
        {
            return Interlocked.Exchange(
                ref _cleartextEstablished,
                1) == 0;
        }
    }

    /// <summary>
    /// Correlates Kestrel's listener and relay endpoint with the original proxy tunnel.
    /// The entry lives only as long as the bidirectional byte relay.
    /// </summary>
    internal sealed class InterceptedTunnelRegistry
    {
        private readonly ConcurrentDictionary<
            InterceptedTunnelKey,
            InterceptedTunnelContext> _tunnels =
                new();

        internal void Register(
            int listenerPort,
            IPAddress relayAddress,
            int relayPort,
            InterceptedTunnelContext context)
        {
            if (!TryRegister(
                    listenerPort,
                    relayAddress,
                    relayPort,
                    context))
            {
                throw new InvalidOperationException(
                    $"A tunnel is already registered for listener {listenerPort}, relay {relayAddress}:{relayPort}.");
            }
        }

        internal bool TryRegister(
            int listenerPort,
            IPAddress relayAddress,
            int relayPort,
            InterceptedTunnelContext context)
        {
            ArgumentNullException.ThrowIfNull(relayAddress);
            ArgumentNullException.ThrowIfNull(context);
            relayAddress =
                NormalizeRelayAddress(
                    relayAddress);
            return _tunnels.TryAdd(
                new InterceptedTunnelKey(
                    listenerPort,
                    relayAddress,
                    relayPort),
                context);
        }

        internal bool TryGet(
            int listenerPort,
            IPAddress relayAddress,
            int relayPort,
            out InterceptedTunnelContext context)
        {
            relayAddress =
                NormalizeRelayAddress(
                    relayAddress);
            if (relayAddress == null)
            {
                context =
                    null;
                return false;
            }
            return _tunnels.TryGetValue(
                new InterceptedTunnelKey(
                    listenerPort,
                    relayAddress,
                    relayPort),
                out context);
        }

        internal void Remove(
            int listenerPort,
            IPAddress relayAddress,
            int relayPort)
        {
            relayAddress =
                NormalizeRelayAddress(
                    relayAddress);
            if (relayAddress == null)
            {
                return;
            }
            _tunnels.TryRemove(
                new InterceptedTunnelKey(
                    listenerPort,
                    relayAddress,
                    relayPort),
                out _);
        }

        private static IPAddress NormalizeRelayAddress(
            IPAddress address)
        {
            if (address == null)
            {
                return null;
            }
            return address.IsIPv4MappedToIPv6
                ? address.MapToIPv4()
                : address;
        }

        private readonly record struct InterceptedTunnelKey(
            int ListenerPort,
            IPAddress RelayAddress,
            int RelayPort);
    }

    /// <summary>
    /// Handles HTTP/1.1, HTTP/2 and HTTP/3 requests after Kestrel has decoded
    /// an intercepted TLS, cleartext HTTP/1.1 or native HTTP/3 connection.
    /// </summary>
    internal sealed class InterceptedProxyApplication
    {
        private readonly WebServiceProxy _proxy;
        private readonly ICaptureEgress _egress;
        private readonly InterceptedTunnelRegistry _tunnels;
        private readonly Logger _logger;
        private readonly CancellationToken _stoppingToken;
        private readonly BreakpointCoordinator _breakpoints;
        private readonly ProxyRequestReadPolicy _requestReadPolicy;
        private readonly ProxyRequestBufferBudget _requestBufferBudget;
        private readonly Action<int, LogLevel, string> _logObserver;
        private readonly RawHttp1RequestRegistry _rawHttp1Requests;

        internal InterceptedProxyApplication(
            WebServiceProxy proxy,
            ICaptureEgress egress,
            InterceptedTunnelRegistry tunnels,
            Logger logger = null,
            ProxyRequestReadPolicy requestReadPolicy = null,
            ProxyRequestBufferBudget requestBufferBudget = null,
            Action<int, LogLevel, string> logObserver = null,
            RawHttp1RequestRegistry rawHttp1Requests = null,
            CancellationToken stoppingToken = default)
        {
            _proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
            _egress = egress ?? throw new ArgumentNullException(nameof(egress));
            _tunnels = tunnels ?? throw new ArgumentNullException(nameof(tunnels));
            _logger = logger;
            _stoppingToken = stoppingToken;
            _breakpoints = proxy.RequestBreakpoints;
            _requestReadPolicy = requestReadPolicy ?? ProxyRequestReadPolicy.Default;
            _requestReadPolicy.Validate();
            _requestBufferBudget = requestBufferBudget ?? ProxyRequestBufferBudget.Shared;
            _logObserver = logObserver;
            _rawHttp1Requests = rawHttp1Requests ??
                new RawHttp1RequestRegistry(
                    (connectionId, message) => Log(connectionId, LogLevel.ERROR, message),
                    _requestBufferBudget);
        }

        internal RawHttp1RequestRegistry RawHttp1Requests => _rawHttp1Requests;

        internal ProxyRequestReadPolicy RequestReadPolicy => _requestReadPolicy;

        internal async Task InvokeAsync(HttpContext context)
        {
            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted,
                _stoppingToken);
            try
            {
                await ProcessRequestAsync(
                    context,
                    requestCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
            {
                Log(0, LogLevel.DEBUG, "Intercepted request canceled during shutdown or client disconnect.");
                context.Abort();
            }
        }

        private async Task ProcessRequestAsync(
            HttpContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int diagnosticConnectionId = DiagnosticConnectionId(context);

            RawHttp1RequestObservation observedRequest;
            try
            {
                observedRequest =
                    AspNetCoreRequestAdapter.ConsumeObservedRequest(context, _rawHttp1Requests, diagnosticConnectionId);
            }
            catch (RawHttp1RequestBufferBudgetException)
            {
                RejectObserverBudget(context, diagnosticConnectionId);
                return;
            }
            catch (RawHttp1RequestMismatchException)
            {
                context.Abort();
                return;
            }
            using RawHttp1RequestObservation rawRequest = observedRequest;
            if (rawRequest?.Failure is
                    RawHttp1RequestObservationFailure.BufferBudgetExhausted or
                    RawHttp1RequestObservationFailure.UnexpectedObserverFault &&
                RefuseFailedObservation(
                    context,
                    tunnel: null,
                    clientRequest: null,
                    rawRequest: rawRequest,
                    diagnosticConnectionId: diagnosticConnectionId))
            {
                return;
            }

            if (context.Features.Get<IHttpRequestFeature>()?.RawTarget?.Contains('#') == true)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentLength = 0;
                return;
            }
            if (ProxyHeaderUtilities.HasUnsupportedExpectation(
                    context.Request.Headers.Expect.ToString()))
            {
                context.Response.StatusCode = StatusCodes.Status417ExpectationFailed;
                context.Response.ContentLength = 0;
                return;
            }
            string transferEncoding = context.Request.Headers.TransferEncoding.ToString();
            if (ProxyHeaderUtilities.HasMalformedTransferCoding(transferEncoding))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentLength = 0;
                return;
            }
            if (ProxyHeaderUtilities.HasUnsupportedTransferCoding(transferEncoding))
            {
                context.Response.StatusCode = StatusCodes.Status501NotImplemented;
                context.Response.ContentLength = 0;
                return;
            }

            // Native QUIC supplies trusted connection context directly; intercepted TCP
            // uses both loopback endpoints to find the original device connection.
            var tunnel = context.Features.Get<InterceptedTunnelContext>();
            if (tunnel == null &&
                !_tunnels.TryGet(
                    context.Connection.LocalPort,
                    context.Connection.RemoteIpAddress,
                    context.Connection.RemotePort,
                    out tunnel))
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            ClientRequest clientRequest;
            try
            {
                clientRequest =
                    await AspNetCoreRequestAdapter.CreateAsync(
                        context,
                        _proxy.GetNextRequestID(),
                        cancellationToken,
                        _requestReadPolicy,
                        _requestBufferBudget)
                        .ConfigureAwait(false);
            }
            catch (ProxyRequestBodyReadException ex)
            {
                int statusCode = ex.Failure switch
                {
                    ProxyRequestBodyReadFailure.InactivityTimeout or
                    ProxyRequestBodyReadFailure.TotalTimeout => StatusCodes.Status408RequestTimeout,
                    ProxyRequestBodyReadFailure.BodyTooLarge => StatusCodes.Status413PayloadTooLarge,
                    _ => StatusCodes.Status503ServiceUnavailable,
                };
                string limit = ex.Failure switch
                {
                    ProxyRequestBodyReadFailure.InactivityTimeout =>
                        $"the {_requestReadPolicy.BodyInactivityTimeout:g} request-body inactivity limit",
                    ProxyRequestBodyReadFailure.TotalTimeout =>
                        $"the {_requestReadPolicy.BodyTotalTimeout:g} total request-body time limit",
                    ProxyRequestBodyReadFailure.BodyTooLarge =>
                        $"the {_requestReadPolicy.MaxBodyBytes} byte request-body size limit",
                    _ =>
                        $"the {_requestBufferBudget.MaximumBytes} byte aggregate request-buffer budget",
                };
                Log(tunnel.ConnectionId, LogLevel.WARN, $"Intercepted request body rejected at {limit}.");
                context.Response.StatusCode = statusCode;
                context.Response.ContentLength = 0;
                if (context.Request.Protocol.StartsWith("HTTP/1.", StringComparison.Ordinal))
                    context.Response.Headers.Connection = "close";
                return;
            }
            if (RefuseFailedObservation(context, tunnel, clientRequest, rawRequest))
            {
                return;
            }

            if (tunnel.RequiresConnectAuthority)
            {
                (HttpStatusCode Status, string Reason)?
                    targetFailure =
                        ValidateClearTunnelTarget(
                            context,
                            clientRequest,
                            tunnel.ConnectRequest);
                if (targetFailure.HasValue)
                {
                    await RejectUnrecordedClearTunnelRequestAsync(
                        context,
                        targetFailure.Value.Status)
                        .ConfigureAwait(false);
                    return;
                }

                if (tunnel.TryMarkCleartextEstablished())
                {
                    _proxy.RaiseCleartextConnectEstablished(
                        tunnel.ConnectionId,
                        tunnel.ConnectRequest,
                        tunnel.ProcessContext);
                }
            }

            if (ProxyHeaderUtilities.HasUnsupportedTransferCoding(clientRequest))
            {
                context.Response.StatusCode = StatusCodes.Status501NotImplemented;
                context.Response.ContentLength = 0;
                return;
            }
            bool incomingGatewayLoop = _egress.IsGatewayLoop(clientRequest.Headers.GetHeaderValuesAsList("Via"));

            if (!await _proxy.RaiseReceivedWebRequestAsync(
                tunnel.ConnectionId,
                clientRequest,
                cancellationToken,
                tunnel.ProcessContext).ConfigureAwait(false))
            {
                context.Abort();
                return;
            }
            if (RefuseFailedObservation(context, tunnel, clientRequest, rawRequest))
            {
                return;
            }

            if (tunnel.RequiresConnectAuthority)
            {
                (HttpStatusCode Status, string Reason)?
                    targetFailure =
                        ValidateClearTunnelTarget(
                            context,
                            clientRequest,
                            tunnel.ConnectRequest);
                if (targetFailure.HasValue)
                {
                    await CommitProxyResponseAsync(
                        context,
                        tunnel,
                        clientRequest,
                        targetFailure.Value.Status,
                        targetFailure.Value.Reason)
                        .ConfigureAwait(false);
                    return;
                }
            }

            if (ProxyHeaderUtilities.HasUnsupportedTransferCoding(clientRequest))
            {
                context.Response.StatusCode = StatusCodes.Status501NotImplemented;
                context.Response.ContentLength = 0;
                return;
            }

            Uri uri = ProxyUriFactory.Create(clientRequest);
            if (!HostListEntry.IsSupportedTargetScheme(uri.Scheme))
            {
                Log(tunnel.ConnectionId, LogLevel.WARN, "Client request used an unsupported target scheme.");
                context.Abort();
                return;
            }
            ConfigureBreakpointEditValidation(clientRequest, uri);
            bool webSocket = context.WebSockets.IsWebSocketRequest;
            BreakpointFlight flight = webSocket || HttpProtocol.IsHttp3(context.Request.Protocol)
                ? null
                : _breakpoints?.BeginFlight(clientRequest.Method, uri);
            if (flight?.RequestBeforeAutoResponder == true &&
                !await AcceptBreakpointAsync(
                    context,
                    tunnel,
                    clientRequest,
                    uri,
                    flight,
                    BreakpointStage.Request,
                    null,
                    EgressProvenance.NotForwarded,
                    cancellationToken).ConfigureAwait(false))
            {
                return;
            }
            if (flight?.RequestBeforeAutoResponder == true)
            {
                uri = ProxyUriFactory.Create(clientRequest);
            }
            if (!webSocket)
            {
                var decision = _proxy.AutoResponder.Evaluate(clientRequest.Method, uri);
                if (decision.Matched)
                {
                    await Task.Delay(decision.Rule?.DelayMilliseconds ?? 0, cancellationToken).ConfigureAwait(false);
                    if (decision.Rule is { Action: AutoResponderAction.Drop or AutoResponderAction.Reset } failureRule)
                    {
                        ResponseIntervention intervention = failureRule.Action switch
                        {
                            AutoResponderAction.Drop => ResponseIntervention.ForAutoResponderDrop(failureRule.Id),
                            AutoResponderAction.Reset => ResponseIntervention.ForAutoResponderReset(failureRule.Id),
                            _ => throw new InvalidOperationException("The AutoResponder failure action is invalid."),
                        };
                        if (!_proxy.RaiseRequestIntervention(
                                tunnel.ConnectionId, clientRequest, intervention, tunnel.ProcessContext, cancellationToken))
                        {
                            context.Abort();
                            return;
                        }
                        Log(tunnel.ConnectionId, LogLevel.INFO,
                            $"AutoResponder {failureRule.Action.ToString().ToLowerInvariant()} action applied.");
                        // On HTTP/2 this terminates only the matching stream; siblings remain usable.
                        context.Abort();
                        return;
                    }
                    ServerResponse mock = decision.CreateResponse(clientRequest);
                    if (HttpMethods.IsHead(clientRequest.Method))
                        mock.BodyBytes = Array.Empty<byte>();
                    if (flight != null &&
                        !await AcceptBreakpointAsync(
                            context,
                            tunnel,
                            clientRequest,
                            uri,
                            flight,
                            BreakpointStage.MockResponse,
                            mock,
                            EgressProvenance.NotForwarded,
                            cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }
                    await WriteResponseAsync(context, tunnel.ConnectionId, mock, true, cancellationToken).ConfigureAwait(false);
                    await context.Response.CompleteAsync().ConfigureAwait(false);
                    if (_proxy.TryRegisterStreamedResponseFinalizer(
                            tunnel.ConnectionId, clientRequest, mock, tunnel.ProcessContext,
                            out WebServiceProxy.StreamedResponseFinalizer finalizer, proxyGenerated: true))
                        finalizer.Complete(DateTime.Now, prepareResponse: null);
                    return;
                }
            }

            // Tunnel targets can still name this listener and must be checked for self-forwarding.
            if (_proxy.IsOwnListener(uri.Host, uri.Port))
            {
                Log(tunnel.ConnectionId, LogLevel.WARN, "Refused a request that targets this proxy's own listener.");
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    HttpStatusCode.LoopDetected,
                    "Loop Detected").ConfigureAwait(false);
                return;
            }

            if (webSocket)
            {
                if (incomingGatewayLoop || _egress.IsGatewayLoop(clientRequest.Headers.GetHeaderValuesAsList("Via")))
                {
                    await CommitProxyResponseAsync(
                        context,
                        tunnel,
                        clientRequest,
                        HttpStatusCode.LoopDetected,
                        "Loop Detected").ConfigureAwait(false);
                    return;
                }
                if (!await TrySelectWebSocketEgressAsync(context, tunnel, clientRequest, rawRequest, cancellationToken)
                        .ConfigureAwait(false))
                {
                    return;
                }
                await ProxyWebSocketAsync(
                    context,
                    tunnel,
                    uri,
                    clientRequest,
                    rawRequest,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (flight != null && !flight.RequestBeforeAutoResponder &&
                !await AcceptBreakpointAsync(
                    context,
                    tunnel,
                    clientRequest,
                    uri,
                    flight,
                    BreakpointStage.Request,
                    null,
                    EgressProvenance.NotForwarded,
                    cancellationToken).ConfigureAwait(false))
            {
                return;
            }
            if (incomingGatewayLoop || _egress.IsGatewayLoop(clientRequest.Headers.GetHeaderValuesAsList("Via")))
            {
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    HttpStatusCode.LoopDetected,
                    "Loop Detected").ConfigureAwait(false);
                return;
            }
            using HttpRequestMessage upstreamRequest =
                ProxyHttpRequestFactory.Create(clientRequest, uri, rawRequest?.ConnectionHeaderNames);
            if (RefuseFailedObservation(context, tunnel, clientRequest, rawRequest))
            {
                return;
            }
            if (!_proxy.SelectRequestEgress(
                    tunnel.ConnectionId,
                    clientRequest,
                    tunnel.ProcessContext,
                    _egress,
                    cancellationToken))
            {
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    HttpStatusCode.BadGateway,
                    "Bad Gateway").ConfigureAwait(false);
                return;
            }
            HttpResponseMessage upstreamResponse;
            if (RefuseFailedObservation(context, tunnel, clientRequest, rawRequest))
            {
                return;
            }
            try
            {
                upstreamResponse = await _egress.SendAsync(
                    upstreamRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (GatewayFailureDiagnostic.TryGet(ex, out GatewayFailureDiagnostic diagnostic))
            {
                Log(tunnel.ConnectionId, LogLevel.ERROR, GatewayRouteDiagnostics.RequestFailed(diagnostic.Code));
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    diagnostic.Status,
                    diagnostic.Reason).ConfigureAwait(false);
                return;
            }
            catch (HttpRequestException ex)
            {
                Log(
                    tunnel.ConnectionId,
                    LogLevel.ERROR,
                    _egress.Provenance == EgressProvenance.Upstream
                        ? GatewayRouteDiagnostics.RequestFailed("gateway.request")
                        : $"Upstream HTTP request to {uri} failed: {ex.Message}");
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    HttpStatusCode.BadGateway,
                    "Bad Gateway").ConfigureAwait(false);
                return;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log(tunnel.ConnectionId, LogLevel.ERROR, $"Upstream HTTP request to {uri} timed out: {ex.Message}");
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    HttpStatusCode.GatewayTimeout,
                    "Gateway Timeout").ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log(tunnel.ConnectionId, LogLevel.ERROR, $"Upstream HTTP request to {uri} timed out: {ex.Message}");
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    HttpStatusCode.GatewayTimeout,
                    "Gateway Timeout").ConfigureAwait(false);
                return;
            }
            using (upstreamResponse)
            {
                await RelayResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    upstreamRequest,
                    upstreamResponse,
                    flight,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        internal async Task<bool> TrySelectWebSocketEgressAsync(
            HttpContext context,
            InterceptedTunnelContext tunnel,
            ClientRequest clientRequest,
            RawHttp1RequestObservation rawRequest,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(tunnel);
            ArgumentNullException.ThrowIfNull(clientRequest);
            if (RefuseFailedObservation(context, tunnel, clientRequest, rawRequest))
            {
                return false;
            }
            if (_proxy.SelectRequestEgress(
                    tunnel.ConnectionId,
                    clientRequest,
                    tunnel.ProcessContext,
                    _egress,
                    cancellationToken))
            {
                return true;
            }
            await CommitProxyResponseAsync(
                context,
                tunnel,
                clientRequest,
                HttpStatusCode.BadGateway,
                "Bad Gateway").ConfigureAwait(false);
            return false;
        }

        private int DiagnosticConnectionId(HttpContext context)
        {
            InterceptedTunnelContext tunnel = context.Features.Get<InterceptedTunnelContext>();
            if (tunnel != null)
            {
                return tunnel.ConnectionId;
            }
            return _tunnels.TryGet(
                    context.Connection.LocalPort,
                    context.Connection.RemoteIpAddress,
                    context.Connection.RemotePort,
                    out tunnel)
                ? tunnel.ConnectionId
                : 0;
        }

        private static (
            HttpStatusCode Status,
            string Reason)?
            ValidateClearTunnelTarget(
                HttpContext context,
                ClientRequest request,
                ClientRequest connectRequest)
        {
            if (!TryGetCanonicalConnectAuthority(
                    connectRequest,
                    out string connectHost,
                    out int connectPort) ||
                !TryGetCanonicalAuthority(
                    request.Host,
                    request.Port,
                    out string requestHost))
            {
                return (
                    HttpStatusCode.BadRequest,
                    "Bad Request");
            }

            if (!string.Equals(
                    request.Scheme,
                    Uri.UriSchemeHttp,
                    StringComparison.OrdinalIgnoreCase) ||
                !AuthorityMatches(
                    connectHost,
                    connectPort,
                    requestHost,
                    request.Port))
            {
                return (
                    HttpStatusCode.MisdirectedRequest,
                    "Misdirected Request");
            }

            if (!HostAuthority.TryParse(
                    request.Headers["Host"],
                    out string headerHost,
                    out int? headerPort) ||
                !HostAuthority.TryNormalizeHost(
                    headerHost,
                    out string canonicalHeaderHost))
            {
                return (
                    HttpStatusCode.BadRequest,
                    "Bad Request");
            }

            if (!AuthorityMatches(
                    connectHost,
                    connectPort,
                    canonicalHeaderHost,
                    headerPort ?? 80))
            {
                return (
                    HttpStatusCode.MisdirectedRequest,
                    "Misdirected Request");
            }

            (
                HttpStatusCode Status,
                string Reason)? rawTargetFailure =
                    ValidateAbsoluteClearTarget(
                        context.Features
                            .Get<IHttpRequestFeature>()
                            ?.RawTarget,
                        connectHost,
                        connectPort);
            return rawTargetFailure ??
                ValidateAbsoluteClearTarget(
                    request.Path,
                    connectHost,
                    connectPort);
        }

        private static bool TryGetCanonicalConnectAuthority(
            ClientRequest connectRequest,
            out string host,
            out int port)
        {
            if (HostAuthority.TryParse(
                    connectRequest.Path,
                    out string parsedHost,
                    out int? parsedPort))
            {
                host =
                    parsedHost;
                port =
                    parsedPort ?? 443;
            }
            else
            {
                host =
                    connectRequest.Host;
                port =
                    connectRequest.Port;
            }

            if (!TryGetCanonicalAuthority(
                    host,
                    port,
                    out string canonicalHost))
            {
                return false;
            }

            host =
                canonicalHost;
            return true;
        }

        private static bool TryGetCanonicalAuthority(
            string host,
            int port,
            out string canonicalHost)
        {
            canonicalHost =
                null;
            return port is > 0 and <= IPEndPoint.MaxPort &&
                HostAuthority.TryNormalizeHost(
                    host,
                    out canonicalHost);
        }

        private static bool AuthorityMatches(
            string expectedHost,
            int expectedPort,
            string actualHost,
            int actualPort)
        {
            return expectedPort == actualPort &&
                string.Equals(
                    expectedHost,
                    actualHost,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static (
            HttpStatusCode Status,
            string Reason)?
            ValidateAbsoluteClearTarget(
                string target,
                string connectHost,
                int connectPort)
        {
            int schemeEnd =
                target?.IndexOf(
                    "://",
                    StringComparison.Ordinal) ??
                -1;
            if (schemeEnd <= 0 ||
                !Uri.CheckSchemeName(
                    target[..schemeEnd]))
            {
                return null;
            }

            if (!Uri.TryCreate(
                    target,
                    UriKind.Absolute,
                    out Uri uri) ||
                !TryGetCanonicalAuthority(
                    uri.Host,
                    uri.Port,
                    out string targetHost))
            {
                return (
                    HttpStatusCode.BadRequest,
                    "Bad Request");
            }

            if ((uri.Scheme != Uri.UriSchemeHttp &&
                 !string.Equals(
                     uri.Scheme,
                     "ws",
                     StringComparison.OrdinalIgnoreCase)) ||
                !AuthorityMatches(
                    connectHost,
                    connectPort,
                    targetHost,
                    uri.Port))
            {
                return (
                    HttpStatusCode.MisdirectedRequest,
                    "Misdirected Request");
            }

            return null;
        }

        private static async Task
            RejectUnrecordedClearTunnelRequestAsync(
                HttpContext context,
                HttpStatusCode status)
        {
            context.Response.StatusCode =
                (int)status;
            context.Response.ContentLength =
                0;
            context.Response.Headers.Connection =
                "close";
            await context.Response.CompleteAsync()
                .ConfigureAwait(false);
        }

        private async Task<bool> AcceptBreakpointAsync(
            HttpContext context,
            InterceptedTunnelContext tunnel,
            ClientRequest request,
            Uri uri,
            BreakpointFlight flight,
            BreakpointStage stage,
            ServerResponse response,
            EgressProvenance provenance,
            CancellationToken cancellationToken)
        {
            BreakpointWaitStatus disposition = await _breakpoints.PauseAsync(
                flight,
                stage,
                request,
                uri,
                cancellationToken,
                response,
                provenance).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (_proxy.EndsWithoutResponse(
                disposition,
                tunnel.ConnectionId,
                request,
                tunnel.ProcessContext,
                cancellationToken))
            {
                context.Abort();
                return false;
            }
            if (disposition == BreakpointWaitStatus.Resumed)
            {
                return true;
            }
            var rejection = BreakpointRejection.From(disposition);
            await CommitProxyResponseAsync(
                context,
                tunnel,
                request,
                rejection.Status,
                rejection.Reason,
                rejection.Intervention).ConfigureAwait(false);
            return false;
        }

        private void ConfigureBreakpointEditValidation(
            ClientRequest request,
            Uri originalTarget)
        {
            bool originalBypass = _proxy.BypassList?.IsBypassed(originalTarget.Host) == true;
            request.TransportEditValidator = (_, target) =>
            {
                if (_proxy.IsOwnListenerForEdit(target.Host, target.Port))
                {
                    return BreakpointEditDecisionStatus.TargetRefused;
                }
                bool editedBypass = _proxy.BypassList?.IsBypassed(target.Host) == true;
                return editedBypass == originalBypass
                    ? null
                    : BreakpointEditDecisionStatus.TargetRefused;
            };
        }

        // Buffers the response so scripts can change it, unless it streams (event streams, audio,
        // video, Stream all, or a body past the capture limit). Kestrel frames it for the client:
        // without a Content-Length it is chunked on HTTP/1.1 and plain DATA frames on HTTP/2.
        private async Task RelayResponseAsync(
            HttpContext context,
            InterceptedTunnelContext tunnel,
            ClientRequest clientRequest,
            HttpRequestMessage outbound,
            HttpResponseMessage upstreamResponse,
            BreakpointFlight flight,
            CancellationToken cancellationToken)
        {
            if (ProxyResponseStreaming.HasMessageBody(clientRequest.Method, upstreamResponse.StatusCode) &&
                ProxyHeaderUtilities.HasUnsupportedTransferCoding(upstreamResponse.Headers))
            {
                Log(
                    tunnel.ConnectionId,
                    LogLevel.ERROR,
                    $"Upstream response for {clientRequest.Method} {clientRequest.Host}{clientRequest.Path} used " +
                    $"unsupported transfer coding: {upstreamResponse.Headers.TransferEncoding}.");
                await CommitProxyResponseAsync(
                    context,
                    tunnel,
                    clientRequest,
                    HttpStatusCode.BadGateway,
                    "Bad Gateway").ConfigureAwait(false);
                return;
            }

            long? declaredLength = upstreamResponse.Content.Headers.ContentLength;
            ServerResponse serverResponse = CreateServerResponse(clientRequest, upstreamResponse);
            if (!ProxyResponseStreaming.HasMessageBody(clientRequest.Method, upstreamResponse.StatusCode))
            {
                await SendBufferedOriginAsync(
                    context,
                    tunnel,
                    clientRequest,
                    outbound,
                    serverResponse,
                    declaredLength.HasValue,
                    flight,
                    cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            ResponseStreamingOptions options = _proxy.EffectiveResponseStreaming;
            Stream body = await upstreamResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var reader = new IdleTimeoutReader(body, _egress.Timeout, cancellationToken);
            var capture = new CapturedResponseBody(options.CaptureLimitBytes);
            ReadOnlyMemory<byte> overflow = ReadOnlyMemory<byte>.Empty;
            if (!ProxyResponseStreaming.StreamsImmediately(upstreamResponse, options))
            {
                BufferedResponseBody buffered;
                try
                {
                    buffered = await ProxyResponseStreaming.ReadUpToLimitAsync(
                        reader,
                        options.CaptureLimitBytes,
                        declaredLength).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    Log(
                        tunnel.ConnectionId,
                        LogLevel.ERROR,
                        _egress.Provenance == EgressProvenance.Upstream
                            ? GatewayRouteDiagnostics.RequestFailed("gateway.response")
                            : $"Upstream response for {clientRequest.Method} {clientRequest.Host}{clientRequest.Path} failed: " +
                                ex.Message);
                    await CommitProxyResponseAsync(
                        context,
                        tunnel,
                        clientRequest,
                        HttpStatusCode.BadGateway,
                        "Bad Gateway").ConfigureAwait(false);
                    return;
                }
                catch (TimeoutException ex)
                {
                    Log(
                        tunnel.ConnectionId,
                        LogLevel.ERROR,
                        _egress.Provenance == EgressProvenance.Upstream
                            ? GatewayRouteDiagnostics.RequestFailed("gateway.response-timeout")
                            : $"Upstream response for {clientRequest.Method} {clientRequest.Host}{clientRequest.Path} timed out: " +
                                ex.Message);
                    await CommitProxyResponseAsync(
                        context,
                        tunnel,
                        clientRequest,
                        HttpStatusCode.GatewayTimeout,
                        "Gateway Timeout").ConfigureAwait(false);
                    return;
                }

                capture = buffered.Capture;
                overflow = buffered.Overflow;
                if (buffered.Complete)
                {
                    // Keep the full response mutable until scripts have run, matching
                    // the behavior of the original HTTP/1 proxy implementation.
                    serverResponse.BodyBytes = capture.Freeze();
                    serverResponse.Trailers.CopyFrom(upstreamResponse.TrailingHeaders);
                    await SendBufferedOriginAsync(
                        context,
                        tunnel,
                        clientRequest,
                        outbound,
                        serverResponse,
                        declaredLength.HasValue,
                        flight,
                        cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
            }

            await StreamResponseAsync(
                context,
                tunnel,
                clientRequest,
                serverResponse,
                upstreamResponse,
                reader,
                capture,
                overflow,
                declaredLength,
                cancellationToken).ConfigureAwait(false);
        }

        private async Task SendBufferedOriginAsync(HttpContext context, InterceptedTunnelContext tunnel, ClientRequest request,
            HttpRequestMessage outbound, ServerResponse response, bool declaredLength, BreakpointFlight flight,
            CancellationToken ct)
        {
            BreakpointFlight matched = _breakpoints?.MatchesOriginResponse(flight, outbound) == true ? flight : null;
            var decision = await _proxy.EvaluateBufferedOriginAsync(
                _breakpoints,
                matched,
                tunnel.ConnectionId,
                request,
                outbound.RequestUri,
                response,
                tunnel.ProcessContext,
                _egress.Provenance,
                ct).ConfigureAwait(false);
            if (decision != BreakpointWaitStatus.Resumed)
            {
                if (decision is BreakpointWaitStatus.Aborted or BreakpointWaitStatus.TimedOut or BreakpointWaitStatus.QueueFull)
                {
                    var rejection = BreakpointRejection.From(decision);
                    await CommitProxyResponseAsync(context, tunnel, request, rejection.Status, rejection.Reason,
                        rejection.Intervention).ConfigureAwait(false);
                }
                else
                {
                    // Refusal or shutdown ends only this stream without a response.
                    _ = _proxy.EndsWithoutResponse(decision, tunnel.ConnectionId, request, tunnel.ProcessContext, ct);
                    context.Abort();
                }
                return;
            }
            await WriteResponseAsync(context, tunnel.ConnectionId, response, declaredLength, ct).ConfigureAwait(false);
            if (matched != null || request.BreakpointEditEvidence != null)
            {
                await context.Response.CompleteAsync().ConfigureAwait(false);
                if (context.RequestAborted.IsCancellationRequested) return;
                if (!HttpContentRules.ResponseMayCarryContent(context.Request.Method, context.Response.StatusCode))
                    response.BodyBytes = Array.Empty<byte>();
                _proxy.CompleteBufferedOrigin(tunnel.ConnectionId, request, response, tunnel.ProcessContext);
            }
        }

        private async Task CommitProxyResponseAsync(
            HttpContext context,
            InterceptedTunnelContext tunnel,
            ClientRequest request,
            HttpStatusCode status,
            string reason,
            ResponseIntervention? intervention = null)
        {
            if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
                return;

            context.Response.StatusCode = (int)status;
            context.Response.ContentLength = 0;
            try
            {
                await context.Response.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is IOException or
                OperationCanceledException or
                ObjectDisposedException)
            {
                Log(
                    tunnel.ConnectionId,
                    LogLevel.WARN,
                    $"Client connection ended while writing a proxy-generated response: {ex.Message}");
                return;
            }
            DateTime committedAt = DateTime.Now;
            var response = new ServerResponse
            {
                RequestNumber = request.RequestNumber,
                StreamId = request.StreamId,
                Version = context.Request.Protocol,
                Status = ((int)status).ToString(CultureInfo.InvariantCulture),
                StatusDescription = reason,
                BodyBytes = Array.Empty<byte>(),
                Intervention = intervention ?? ResponseIntervention.ProxyGenerated,
            };
            foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> header in
                context.Response.Headers)
            {
                HeaderCollection destination = ProxyHeaderUtilities.IsContentHeader(header.Key)
                    ? response.ContentHeaders
                    : response.Headers;
                foreach (string value in header.Value)
                    destination.Add(header.Key, value);
            }
            if (!response.ContentHeaders.Contains("Content-Length"))
                response.ContentHeaders["Content-Length"] = "0";

            if (_proxy.TryRegisterStreamedResponseFinalizer(
                    tunnel.ConnectionId,
                    request,
                    response,
                    tunnel.ProcessContext,
                    out WebServiceProxy.StreamedResponseFinalizer finalizer,
                    proxyGenerated: true))
            {
                finalizer.Complete(committedAt, prepareResponse: null);
            }
        }

        // The headers go out first; the body follows as it arrives, teed into a capture copy that
        // keeps up to the capture limit. Scripts see that copy only after the body has ended.
        private async Task StreamResponseAsync(
            HttpContext context,
            InterceptedTunnelContext tunnel,
            ClientRequest clientRequest,
            ServerResponse serverResponse,
            HttpResponseMessage upstreamResponse,
            IdleTimeoutReader reader,
            CapturedResponseBody capture,
            ReadOnlyMemory<byte> overflow,
            long? declaredLength,
            CancellationToken cancellationToken)
        {
            WebServiceProxy.StreamedResponseFinalizer finalizer =
                _proxy.RegisterStreamedResponseFinalizer(
                    tunnel.ConnectionId,
                    clientRequest,
                    serverResponse,
                    tunnel.ProcessContext);
            DateTime? transportEndedAt = null;
            try
            {
                using (upstreamResponse)
                {
                    try
                    {
                        HttpResponse response = context.Response;
                        response.StatusCode = int.Parse(serverResponse.Status, CultureInfo.InvariantCulture);
                        CopyResponseHeaders(serverResponse, response);
                        response.ContentLength = declaredLength;
                        if (response.SupportsTrailers())
                        {
                            foreach (string name in ProxyHeaderUtilities.AllowedTrailerNames(upstreamResponse.Headers))
                                response.DeclareTrailer(name);
                        }

                        await response.StartAsync(cancellationToken).ConfigureAwait(false);
                        serverResponse.BodyBytes = Array.Empty<byte>();
                        serverResponse.CaptureTruncatedAt = 0;
                        await _proxy.RaiseWebResponseProgressAsync(
                            tunnel.ConnectionId,
                            clientRequest,
                            serverResponse,
                            _stoppingToken,
                            tunnel.ProcessContext).ConfigureAwait(false);

                        await ProxyResponseStreaming.RelayBodyAsync(
                            reader,
                            capture,
                            overflow,
                            async data =>
                            {
                                await response.Body.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                            },
                            NotifyCaptureAsync).ConfigureAwait(false);

                        serverResponse.Trailers.CopyFrom(upstreamResponse.TrailingHeaders);
                        AppendTrailers(response, serverResponse.Trailers, tunnel.ConnectionId);
                        await response.CompleteAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (
                        ex is IOException or HttpRequestException or TimeoutException or OperationCanceledException)
                    {
                        if (!_stoppingToken.IsCancellationRequested)
                        {
                            Log(
                                tunnel.ConnectionId,
                                LogLevel.WARN,
                                _egress.Provenance == EgressProvenance.Upstream
                                    ? "The configured gateway stream ended early (gateway.stream)."
                                    : $"Streamed response ended early: {ex.Message}");
                        }
                        context.Abort();
                    }
                    finally
                    {
                        transportEndedAt = DateTime.Now;
                    }
                }
            }
            finally
            {
                finalizer.Complete(
                    transportEndedAt ?? DateTime.Now,
                    () => capture.CopyFinalTo(serverResponse));
            }

            // Capture updates use the proxy's stop token: the client may already have hung up.
            Task NotifyCaptureAsync()
            {
                capture.CopyProgressTo(serverResponse);
                return _proxy.RaiseWebResponseProgressAsync(
                    tunnel.ConnectionId,
                    clientRequest,
                    serverResponse,
                    _stoppingToken,
                    tunnel.ProcessContext);
            }
        }

        // Kestrel sends trailers only over HTTP/2; HTTP/1.1 clients get the body without them.
        private void AppendTrailers(HttpResponse response, HeaderCollection trailers, int connectionId)
        {
            if (trailers.Count == 0 || !response.SupportsTrailers())
                return;

            foreach (KeyValuePair<string, IEnumerable<string>> trailer in trailers)
            {
                if (!ProxyHeaderUtilities.IsAllowedTrailerField(trailer.Key))
                    continue;
                try
                {
                    response.AppendTrailer(
                        trailer.Key,
                        new Microsoft.Extensions.Primitives.StringValues(new List<string>(trailer.Value).ToArray()));
                }
                catch (InvalidOperationException ex)
                {
                    Log(connectionId, LogLevel.WARN, $"Could not forward trailer {trailer.Key}: {ex.Message}");
                }
            }
        }

        private async Task ProxyWebSocketAsync(
            HttpContext context,
            InterceptedTunnelContext tunnel,
            Uri uri,
            ClientRequest clientRequest,
            RawHttp1RequestObservation rawRequest,
            CancellationToken cancellationToken)
        {
            var headers = new List<KeyValuePair<string, string>>();
            ISet<string> connectionHeaderNames =
                ProxyHeaderUtilities.GetConnectionHeaderNames(clientRequest.Headers, rawRequest?.ConnectionHeaderNames);
            foreach (KeyValuePair<string, IEnumerable<string>> header in clientRequest.Headers)
            {
                if (ProxyHeaderUtilities.IsWebSocketHandshakeHeader(header.Key) ||
                    ProxyHeaderUtilities.IsHopByHopHeader(header.Key, connectionHeaderNames))
                {
                    continue;
                }

                foreach (string value in header.Value)
                    headers.Add(new(header.Key, value));
            }

            string[] subProtocols = context.WebSockets.WebSocketRequestedProtocols.ToArray();

            var upstreamUri = new UriBuilder(uri)
            {
                Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                Port = uri.IsDefaultPort ? -1 : uri.Port
            }.Uri;

            ClientWebSocket upstream = null;
            if (RefuseFailedObservation(context, tunnel, clientRequest, rawRequest))
            {
                return;
            }
            try
            {
                upstream = await _egress.OpenWebSocketAsync(upstreamUri, headers, subProtocols, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is WebSocketException or HttpRequestException or CaptureWebSocketConnectException ||
                GatewayFailureDiagnostic.TryGet(ex, out _))
            {
                // A failure racing with client abort or shutdown is a cancellation.
                cancellationToken.ThrowIfCancellationRequested();
                using ClientWebSocket failed =
                    ex is CaptureWebSocketConnectException connect ? connect.WebSocket : upstream;
                RespondToFailedUpgrade(context, tunnel.ConnectionId, failed, ex);
                return;
            }
            using (upstream)
            {
                var opened = new WebSocketOpenedEventArgs
                {
                    Timestamp = DateTime.Now,
                    ConnectionID = tunnel.ConnectionId,
                    RequestNumber = clientRequest.RequestNumber,
                    RemoteEndPoint = upstreamUri.ToString(),
                    SubProtocol = upstream.SubProtocol,
                    AcceptConnection = true,
                    ProcessContext = tunnel.ProcessContext,
                };
                _proxy.RaiseWebSocketOpened(opened);
                if (!opened.AcceptConnection)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                try
                {
                    using WebSocket downstream =
                        await context.WebSockets.AcceptWebSocketAsync(upstream.SubProtocol).ConfigureAwait(false);
                    rawRequest?.AcceptUpgrade();

                    // Canceling a pending receive aborts its socket, so let both peers
                    // complete a normal close handshake before stopping either relay.
                    using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                    Task<bool> downstreamToUpstream = RelayWebSocketAsync(
                        downstream,
                        upstream,
                        tunnel,
                        clientRequest,
                        fromHost: false,
                        relayCancellation.Token);
                    Task<bool> upstreamToDownstream = RelayWebSocketAsync(
                        upstream,
                        downstream,
                        tunnel,
                        clientRequest,
                        fromHost: true,
                        relayCancellation.Token);

                    Task bothRelays = Task.WhenAll(downstreamToUpstream, upstreamToDownstream);
                    try
                    {
                        Task<bool> firstCompleted = await Task.WhenAny(downstreamToUpstream, upstreamToDownstream)
                            .ConfigureAwait(false);
                        if (await firstCompleted.ConfigureAwait(false))
                        {
                            try
                            {
                                await bothRelays.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (TimeoutException)
                            {
                                Log(tunnel.ConnectionId, LogLevel.WARN, "Timed out waiting for the WebSocket close handshake.");
                            }
                        }
                    }
                    finally
                    {
                        await relayCancellation.CancelAsync().ConfigureAwait(false);
                        await bothRelays.ConfigureAwait(false);
                    }
                }
                finally
                {
                    _proxy.RaiseWebSocketClosed(new WebSocketClosedEventArgs
                    {
                        Timestamp = DateTime.Now,
                        ConnectionID = tunnel.ConnectionId,
                        RequestNumber = clientRequest.RequestNumber,
                        ProcessContext = tunnel.ProcessContext,
                    });
                }
            }
        }

        private bool RefuseFailedObservation(
            HttpContext context,
            InterceptedTunnelContext tunnel,
            ClientRequest clientRequest,
            RawHttp1RequestObservation rawRequest,
            int diagnosticConnectionId = 0)
        {
            RawHttp1RequestObservationFailure failure = rawRequest?.Failure ?? RawHttp1RequestObservationFailure.None;
            if (failure == RawHttp1RequestObservationFailure.None)
            {
                return false;
            }
            int connectionId = tunnel?.ConnectionId ?? diagnosticConnectionId;
            rawRequest.ReportRefusal(connectionId);
            if (clientRequest != null)
            {
                _ = _proxy.CorrectRequestEgress(connectionId, clientRequest, tunnel?.ProcessContext);
            }
            if (failure == RawHttp1RequestObservationFailure.BufferBudgetExhausted)
            {
                RejectObserverBudget(context, connectionId);
            }
            else
            {
                context.Abort();
            }
            return true;
        }

        private void RejectObserverBudget(HttpContext context, int connectionId)
        {
            Log(
                connectionId,
                LogLevel.WARN,
                "The intercepted HTTP/1.x request exhausted " + "the aggregate request-buffer budget " +
                "(interception.http1.budget).");
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentLength = 0;
            context.Response.Headers.Connection = "close";
        }

        // The server either answered the upgrade without switching protocols (for example 401
        // for an expired token) or could not be reached. Give the client that answer, or 502,
        // as the HTTP/1 WebSocket path does, instead of failing the whole request.
        private void RespondToFailedUpgrade(
            HttpContext context,
            int connectionId,
            ClientWebSocket upstream,
            Exception exception)
        {
            if (GatewayFailureDiagnostic.TryGet(exception, out GatewayFailureDiagnostic diagnostic))
            {
                Log(connectionId, LogLevel.ERROR, GatewayRouteDiagnostics.RequestFailed(diagnostic.Code));
                context.Response.StatusCode = (int)diagnostic.Status;
                return;
            }
            int status = upstream == null ? 0 : (int)upstream.HttpStatusCode;
            if (status < StatusCodes.Status200OK)
            {
                Log(
                    connectionId,
                    LogLevel.ERROR,
                    _egress.Provenance == EgressProvenance.Upstream
                        ? "The origin WebSocket handshake failed (origin.websocket)."
                        : $"Upstream WebSocket handshake failed: {exception.GetBaseException().Message}");
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            Log(connectionId, LogLevel.INFO, $"Upstream refused the WebSocket upgrade with status {status}.");
            context.Response.StatusCode = status;
            if (upstream.HttpResponseHeaders == null)
                return;

            foreach (KeyValuePair<string, IEnumerable<string>> header in upstream.HttpResponseHeaders)
            {
                // The upstream body is not available, so its length must not be forwarded.
                if (ProxyHeaderUtilities.IsHopByHopHeader(header.Key) ||
                    ProxyHeaderUtilities.IsWebSocketHandshakeHeader(header.Key) ||
                    string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                context.Response.Headers[header.Key] = new Microsoft.Extensions.Primitives.StringValues(
                    new List<string>(header.Value).ToArray());
            }
        }

        private async Task<bool> RelayWebSocketAsync(
            WebSocket source,
            WebSocket destination,
            InterceptedTunnelContext tunnel,
            ClientRequest clientRequest,
            bool fromHost,
            CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[8192];
            using var message = new MemoryStream();
            bool messageTruncated = false;

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    WebSocketReceiveResult result = await source.ReceiveAsync(
                        buffer,
                        cancellationToken).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await destination.CloseOutputAsync(
                            result.CloseStatus.GetValueOrDefault(WebSocketCloseStatus.NormalClosure),
                            result.CloseStatusDescription,
                            cancellationToken).ConfigureAwait(false);
                        return true;
                    }

                    await destination.SendAsync(
                        new ArraySegment<byte>(buffer, 0, result.Count),
                        result.MessageType,
                        result.EndOfMessage,
                        cancellationToken).ConfigureAwait(false);

                    messageTruncated |= WebSocketProxy.AppendCapturedPayload(
                        message,
                        buffer,
                        result.Count,
                        WebSocketProxy.MaximumCapturedMessageBytes);
                    if (result.EndOfMessage)
                    {
                        _proxy.RaiseWebSocketMessage(new WebSocketMessageEventArgs
                        {
                            Timestamp = DateTime.Now,
                            ConnectionID = tunnel.ConnectionId,
                            RequestNumber = clientRequest.RequestNumber,
                            FromHost = fromHost,
                            MessageType = result.MessageType,
                            Message = message.ToArray(),
                            PayloadTruncated = messageTruncated,
                            ProcessContext = tunnel.ProcessContext,
                            RowKey = clientRequest.RowKey,
                        });
                        message.SetLength(0);
                        messageTruncated = false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (WebSocketException ex)
            {
                Log(
                    tunnel.ConnectionId,
                    LogLevel.ERROR,
                    _egress.Provenance == EgressProvenance.Upstream
                        ? GatewayRouteDiagnostics.StreamFailed("gateway.websocket-stream")
                        : $"WebSocket relay failed: {ex.Message}");
            }
            return false;
        }

        private void Log(int connectionId, LogLevel level, string message)
        {
            _logObserver?.Invoke(connectionId, level, message);
            _logger?.Log(connectionId, level, message);
        }

        // Headers only: RelayResponseAsync reads the body.
        private static ServerResponse CreateServerResponse(
            ClientRequest request,
            HttpResponseMessage response)
        {
            var result = new ServerResponse
            {
                RequestNumber = request.RequestNumber,
                StreamId = request.StreamId,
                Version = GetProtocol(response.Version),
                Status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
                StatusDescription = response.ReasonPhrase,
            };

            // HttpClient de-chunks any body it reads but keeps the header, so drop
            // that coding; bodyless responses keep their headers (nothing decoded).
            if (ProxyResponseStreaming.HasMessageBody(request.Method, response.StatusCode))
                response.Headers.TransferEncodingChunked = false;
            result.Headers.CopyFrom(response.Headers);
            result.ContentHeaders.CopyFrom(response.Content.Headers);
            return result;
        }

        // "HTTP/1.1" or "HTTP/1.0" as the upstream's status line names them, and "HTTP/2" for HTTP/2, which has no minor
        // version.
        private static string GetProtocol(Version version)
        {
            return version.Major >= 2
                ? $"HTTP/{version.Major}"
                : $"HTTP/{version.Major}.{version.Minor}";
        }

        private async Task WriteResponseAsync(
            HttpContext context,
            int connectionId,
            ServerResponse response,
            bool originDeclaredLength,
            CancellationToken cancellationToken)
        {
            var statusCode = int.Parse(response.Status, CultureInfo.InvariantCulture);
            if (context.Request.Protocol is "HTTP/1.0" or "HTTP/1.1")
            {
                context.Features.Get<IHttpResponseFeature>().ReasonPhrase =
                    response.StatusDescription;
            }
            context.Response.StatusCode = statusCode;
            CopyResponseHeaders(response, context.Response);

            if (statusCode < 200 || statusCode == StatusCodes.Status204NoContent)
            {
                context.Response.ContentLength = null;
                return;
            }

            if (statusCode == StatusCodes.Status205ResetContent)
            {
                context.Response.ContentLength = 0;
                return;
            }

            // HEAD and 304 may describe the representation's length, not the
            // empty response body. Preserve that metadata without writing.
            if (HttpMethods.IsHead(context.Request.Method) ||
                statusCode == StatusCodes.Status304NotModified)
            {
                return;
            }

            // Content-Length stays Content-Length, for the possibly script-edited body. A body
            // the origin sent without one stays that way, so trailers can follow it.
            context.Response.ContentLength = originDeclaredLength ? response.BodyBytes.Length : null;
            if (response.Trailers.Count != 0 && context.Response.SupportsTrailers())
            {
                foreach (KeyValuePair<string, IEnumerable<string>> trailer in response.Trailers.Where(
                    trailer => ProxyHeaderUtilities.IsAllowedTrailerField(trailer.Key)))
                    context.Response.DeclareTrailer(trailer.Key);
            }
            for (var offset = 0;
                offset < response.BodyBytes.Length;
                offset += ProxyResponseStreaming.ReadBufferSize)
            {
                await context.Response.Body.WriteAsync(
                    response.BodyBytes.AsMemory(
                        offset,
                        Math.Min(
                            ProxyResponseStreaming.ReadBufferSize,
                            response.BodyBytes.Length - offset)),
                    cancellationToken).ConfigureAwait(false);
            }
            AppendTrailers(context.Response, response.Trailers, connectionId);
        }

        private static void CopyResponseHeaders(ServerResponse source, HttpResponse response)
        {
            var connectionHeaderNames = ProxyHeaderUtilities.GetConnectionHeaderNames(source.Headers);
            CopyHeaders(source.Headers, response, connectionHeaderNames);
            CopyHeaders(source.ContentHeaders, response, connectionHeaderNames);
        }

        private static void CopyHeaders(
            HeaderCollection source,
            HttpResponse response,
            ISet<string> connectionHeaderNames)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> header in source)
            {
                if (ProxyHeaderUtilities.IsHopByHopHeader(header.Key, connectionHeaderNames))
                    continue;

                response.Headers[header.Key] = new Microsoft.Extensions.Primitives.StringValues(
                    new System.Collections.Generic.List<string>(header.Value).ToArray());
            }
        }
    }

    /// <summary>
    /// Private loopback Kestrel host for intercepted TLS and cleartext HTTP/1.1.
    /// The TLS listener performs dynamic certificate selection and ALPN.
    /// </summary>
    internal sealed class InterceptedHttpHost : IAsyncDisposable
    {
        private readonly Func<
            int,
            IPAddress,
            int,
            string,
            X509Certificate2> _certificateSelector;
        private readonly RequestDelegate _application;
        private readonly RawHttp1RequestRegistry _rawHttp1Requests;
        private readonly ProxyRequestReadPolicy _requestReadPolicy;
        private IHost _host;

        internal InterceptedHttpHost(
            Func<
                int,
                IPAddress,
                int,
                string,
                X509Certificate2> certificateSelector,
            RequestDelegate application,
            RawHttp1RequestRegistry rawHttp1Requests = null,
            ProxyRequestReadPolicy requestReadPolicy = null)
        {
            _certificateSelector = certificateSelector ??
                throw new ArgumentNullException(nameof(certificateSelector));
            _application = application ??
                throw new ArgumentNullException(nameof(application));
            if (rawHttp1Requests != null)
            {
                _rawHttp1Requests = rawHttp1Requests;
                _requestReadPolicy = requestReadPolicy ?? ProxyRequestReadPolicy.Default;
            }
            else if (application.Target is InterceptedProxyApplication intercepted)
            {
                _rawHttp1Requests = intercepted.RawHttp1Requests;
                _requestReadPolicy = intercepted.RequestReadPolicy;
            }
            else
            {
                _requestReadPolicy = ProxyRequestReadPolicy.Default;
            }
        }

        internal int Port { get; private set; }
        internal int PlainPort { get; private set; }

        internal async Task StartAsync(CancellationToken cancellationToken)
        {
            if (_host != null)
                throw new InvalidOperationException("The intercepted HTTP host is already running.");

            var builder = new HostBuilder();
            builder.ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseKestrel(options =>
                {
                    // The request adapter applies the shared bounded read policy and
                    // reports 408/413 consistently for HTTP/1.1 and HTTP/2.
                    options.Limits.MinRequestBodyDataRate = null;
                    options.Limits.MaxRequestBodySize = null;
                    options.Limits.MaxRequestHeadersTotalSize = _requestReadPolicy.MaxHeaderBytes;
                    options.Limits.MaxRequestHeaderCount = _requestReadPolicy.MaxHeaderFields;
                    int maximumObservedHeadBytes =
                        checked(options.Limits.MaxRequestLineSize + _requestReadPolicy.MaxHeaderBytes + 4);
                    // Port zero lets the OS choose a collision-free private port.
                    // Only the outer forward proxy connects to this listener.
                    options.Listen(
                        IPAddress.Loopback,
                        0,
                        listenOptions =>
                        {
                            listenOptions.Protocols =
                                HttpProtocols.Http1;
                            if (_rawHttp1Requests != null)
                            {
                                listenOptions.UseRawHttp1Observation(
                                        _rawHttp1Requests,
                                        _requestReadPolicy,
                                        maximumObservedHeadBytes,
                                        tls: false);
                            }
                        });
                    options.Listen(IPAddress.Loopback, 0, listenOptions =>
                    {
                        listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                        listenOptions.UseHttps(httpsOptions =>
                        {
                            httpsOptions.ServerCertificateSelector =
                                (connection, hostName) =>
                                    _certificateSelector(
                                        (connection.LocalEndPoint as IPEndPoint)?.Port ?? 0,
                                        (connection.RemoteEndPoint as IPEndPoint)?.Address,
                                        (connection.RemoteEndPoint as IPEndPoint)?.Port ?? 0,
                                        hostName);
                        });
                        if (_rawHttp1Requests != null)
                        {
                            listenOptions.UseRawHttp1Observation(
                                    _rawHttp1Requests,
                                    _requestReadPolicy,
                                    maximumObservedHeadBytes,
                                    tls: true);
                        }
                    });
                });
                webBuilder.Configure(app =>
                {
                    app.UseWebSockets();
                    app.Run(_application);
                });
            });

            _host = builder.Build();
            await _host.StartAsync(cancellationToken).ConfigureAwait(false);

            var server = _host.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>();
            Uri[] boundAddresses =
                addresses.Addresses
                    .Select(address => new Uri(address))
                    .ToArray();
            PlainPort =
                boundAddresses.Single(
                    address =>
                        string.Equals(
                            address.Scheme,
                            Uri.UriSchemeHttp,
                            StringComparison.OrdinalIgnoreCase))
                    .Port;
            Port =
                boundAddresses.Single(
                    address =>
                        string.Equals(
                            address.Scheme,
                            Uri.UriSchemeHttps,
                            StringComparison.OrdinalIgnoreCase))
                    .Port;
        }

        public ValueTask DisposeAsync()
        {
            return new ValueTask(StopAndDisposeAsync(CancellationToken.None, ProxyShutdownPolicy.Deadline));
        }

        // Graceful until the deadline token (or the default budget) fires, then connections are aborted.
        internal async Task StopAndDisposeAsync(
            CancellationToken deadline,
            TimeSpan? maxDuration = null)
        {
            if (_host == null)
                return;

            var host = _host;
            var hostDisposed = false;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(deadline);
            if (maxDuration.HasValue)
                budget.CancelAfter(maxDuration.Value);
            try
            {
                await ProxyHostShutdown.StopAndDisposeAsync(
                    host,
                    budget.Token).ConfigureAwait(false);
                hostDisposed = true;
            }
            catch (ProxyHostDisposalException)
            {
                throw;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                hostDisposed = true;
                throw;
            }
            finally
            {
                if (hostDisposed && ReferenceEquals(_host, host))
                {
                    _host = null;
                    Port = 0;
                }
            }
        }
    }

    internal static class ProxyUriFactory
    {
        internal static Uri Create(ClientRequest request)
        {
            if (Uri.TryCreate(request.Path, UriKind.Absolute, out Uri uri))
                return uri;

            string path = request.Path;
            string query = string.Empty;
            int queryIndex = path.IndexOf('?');
            if (queryIndex >= 0)
            {
                query = path[queryIndex..];
                path = path[..queryIndex];
            }

            return new UriBuilder(
                request.Scheme,
                request.Host,
                request.Port,
                path,
                query).Uri;
        }
    }

    internal static class ProxyHeaderUtilities
    {
        private static readonly HashSet<string> ForbiddenTrailerFields =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "Age",
                "Authorization",
                "Cache-Control",
                "Cookie",
                "Content-Disposition",
                "Content-Encoding",
                "Content-Length",
                "Content-Location",
                "Content-Range",
                "Content-Type",
                "Date",
                "Expect",
                "Expires",
                "Host",
                "If-Match",
                "If-Modified-Since",
                "If-None-Match",
                "If-Range",
                "If-Unmodified-Since",
                "Location",
                "Max-Forwards",
                "Pragma",
                "Proxy-Authenticate",
                "Proxy-Authentication-Info",
                "Proxy-Authorization",
                "Range",
                "Retry-After",
                "Set-Cookie",
                "Set-Cookie2",
                "Vary",
                "Warning",
                "WWW-Authenticate",
            };

        internal static bool HasUnsupportedTransferCoding(HttpResponseHeaders headers)
        {
            var count = 0;
            foreach (TransferCodingHeaderValue coding in headers.TransferEncoding)
            {
                count++;
                if (!coding.Value.Equals("chunked", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return count > 1;
        }

        internal static bool HasUnsupportedTransferCoding(ClientRequest request) =>
            request.Headers.Contains("Transfer-Encoding");

        internal static bool HasUnsupportedTransferCoding(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            string[] codings = value.Split(',', StringSplitOptions.TrimEntries);
            return codings.Length > 1 &&
                codings[^1].Equals("chunked", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasMalformedTransferCoding(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            string[] codings = value.Split(',', StringSplitOptions.TrimEntries);
            if (codings.Any(string.IsNullOrEmpty) ||
                !codings[^1].Equals("chunked", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return codings.Count(
                coding => coding.Equals("chunked", StringComparison.OrdinalIgnoreCase)) != 1;
        }

        internal static bool HasUnsupportedExpectation(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            return value.Split(
                    ',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(expectation => !expectation.Equals(
                    "100-continue",
                    StringComparison.OrdinalIgnoreCase));
        }

        internal static IEnumerable<string> AllowedTrailerNames(
            HttpResponseHeaders headers,
            HeaderCollection trailers = null)
        {
            IEnumerable<string> declared = headers.Trailer.SelectMany(
                declaration => declaration.Split(
                    ',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            IEnumerable<string> actual = trailers == null
                ? Enumerable.Empty<string>()
                : trailers.Select(trailer => trailer.Key);
            return declared
                .Concat(actual)
                .Where(IsAllowedTrailerField)
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        internal static bool IsAllowedTrailerField(string name)
        {
            if (string.IsNullOrEmpty(name) ||
                ForbiddenTrailerFields.Contains(name) ||
                IsHopByHopHeader(name))
            {
                return false;
            }

            foreach (char character in name)
            {
                if (!char.IsAsciiLetterOrDigit(character) &&
                    !"`!#$%&'*+-.^_|~".Contains(character))
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool IsContentHeader(string headerKey)
        {
            return headerKey.ToLowerInvariant() switch
            {
                "allow" or "content-disposition" or "content-encoding" or
                "content-language" or "content-length" or "content-location" or
                "content-md5" or "content-range" or "content-type" or
                "expires" or "last-modified" => true,
                _ => false
            };
        }

        internal static IEnumerable<string> SplitListTokens(IEnumerable<string> values)
        {
            return values
                .Where(value => value != null)
                .SelectMany(value => value.Split(','))
                .Select(token => token.Trim())
                .Where(token => token.Length != 0);
        }

        internal static HashSet<string> ParseConnectionTokens(IEnumerable<string> connectionValues)
        {
            return SplitListTokens(connectionValues)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        internal static ISet<string> GetConnectionHeaderNames(
            HeaderCollection headers,
            IEnumerable<string> observedNames = null)
        {
            HashSet<string> names =
                ParseConnectionTokens(headers.GetHeaderValuesAsList("Connection") ?? Array.Empty<string>());
            names.UnionWith(observedNames ?? Array.Empty<string>());
            return names;
        }

        internal static bool IsHopByHopHeader(
            string headerKey,
            ISet<string> connectionHeaderNames = null)
        {
            if (connectionHeaderNames?.Contains(headerKey) == true)
                return true;

            return headerKey.ToLowerInvariant() switch
            {
                "connection" or "keep-alive" or "proxy-authenticate" or
                "proxy-authorization" or "proxy-connection" or "te" or
                "trailer" or "transfer-encoding" or "upgrade" => true,
                _ => false
            };
        }

        internal static bool IsWebSocketHandshakeHeader(string headerKey)
        {
            return headerKey.ToLowerInvariant() switch
            {
                "host" or "sec-websocket-accept" or
                "sec-websocket-extensions" or "sec-websocket-key" or
                "sec-websocket-protocol" or "sec-websocket-version" => true,
                _ => false
            };
        }
    }
}
