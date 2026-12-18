// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;

namespace XMAT.WebServiceCapture.Proxy
{
    internal enum GatewayEgressFailure
    {
        InvalidOrigin,
        CapacityExceeded,
        LoopDetected,
        ConnectFailed,
        TlsFailed,
        AuthenticationRequired,
        Refused,
        InvalidResponse,
        ResponseTooLarge,
        Deadline,
    }

    internal sealed class GatewayEgressException : IOException
    {
        internal GatewayEgressException(GatewayEgressFailure failure)
            : base($"The upstream gateway operation failed ({failure}).")
        {
            Failure = failure;
        }

        internal GatewayEgressException(GatewayEgressFailure failure, Exception innerException)
            : base($"The upstream gateway operation failed ({failure}).", innerException)
        {
            Failure = failure;
        }

        internal GatewayEgressFailure Failure { get; }
    }

    internal sealed record GatewayFailureDiagnostic(
        GatewayEgressFailure Failure,
        HttpStatusCode Status,
        string Reason,
        string Code)
    {
        internal static bool TryGet(Exception exception, out GatewayFailureDiagnostic diagnostic)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is GatewayEgressException gateway)
                {
                    diagnostic = Create(gateway.Failure);
                    return true;
                }
            }
            diagnostic = null;
            return false;
        }

        private static GatewayFailureDiagnostic Create(GatewayEgressFailure failure) => failure switch
        {
            GatewayEgressFailure.CapacityExceeded => new(
                failure,
                HttpStatusCode.ServiceUnavailable,
                "Service Unavailable",
                "gateway.capacity"),
            GatewayEgressFailure.Deadline => new(
                failure,
                HttpStatusCode.GatewayTimeout,
                "Gateway Timeout",
                "gateway.deadline"),
            GatewayEgressFailure.LoopDetected => new(
                failure,
                HttpStatusCode.LoopDetected,
                "Loop Detected",
                "gateway.loop"),
            GatewayEgressFailure.AuthenticationRequired => new(
                failure,
                HttpStatusCode.BadGateway,
                "Bad Gateway",
                "gateway.authentication"),
            GatewayEgressFailure.TlsFailed => new(failure, HttpStatusCode.BadGateway, "Bad Gateway", "gateway.tls"),
            GatewayEgressFailure.Refused => new(failure, HttpStatusCode.BadGateway, "Bad Gateway", "gateway.refused"),
            GatewayEgressFailure.ResponseTooLarge => new(
                failure,
                HttpStatusCode.BadGateway,
                "Bad Gateway",
                "gateway.response-too-large"),
            GatewayEgressFailure.InvalidResponse => new(
                failure,
                HttpStatusCode.BadGateway,
                "Bad Gateway",
                "gateway.invalid-response"),
            GatewayEgressFailure.InvalidOrigin => new(
                failure,
                HttpStatusCode.BadGateway,
                "Bad Gateway",
                "gateway.invalid-origin"),
            _ => new(failure, HttpStatusCode.BadGateway, "Bad Gateway", "gateway.connect"),
        };
    }

    internal static class GatewayRouteDiagnostics
    {
        internal static string RequestFailed(string code) =>
            $"The request failed on the configured gateway route ({code}).";

        internal static string StreamFailed(string code) =>
            $"The WebSocket stream failed on the configured gateway route ({code}).";
    }

    internal static class GatewayHopPolicy
    {
        private const int MaximumHops = 16;
        private const int MaximumLength = 4096;

        internal static string CreateMarker() =>
            "xmat-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        internal static bool IsLoop(IEnumerable<string> via, string marker) =>
            IsLoop(via == null ? null : string.Join(",", via), marker);

        internal static bool IsLoop(string via, string marker)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(marker);
            if (string.IsNullOrWhiteSpace(via))
            {
                return false;
            }
            if (via.Length > MaximumLength)
            {
                return true;
            }
            string[] hops = via.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return hops.Length >= MaximumHops || hops.Any(hop =>
            {
                string[] parts = hop.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return parts.Length >= 2 && string.Equals(parts[1], marker, StringComparison.OrdinalIgnoreCase);
            });
        }

        internal static bool TryMark(HttpRequestMessage request, string marker)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentException.ThrowIfNullOrWhiteSpace(marker);
            string hop = "1.1 " + marker;
            string via = request.Headers.TryGetValues("Via", out IEnumerable<string> values)
                    ? string.Join(",", values)
                    : null;
            if (IsLoop(via, marker))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(via) && via.Length > MaximumLength - hop.Length - 2)
            {
                return false;
            }
            return request.Headers.TryAddWithoutValidation("Via", hop);
        }
    }

    internal interface ICaptureEgress : IAsyncDisposable
    {
        EgressProvenance Provenance { get; }
        TimeSpan Timeout { get; }
        bool IsGatewayLoop(IEnumerable<string> via);

        Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            HttpCompletionOption completionOption,
            CancellationToken cancellationToken);

        Task<ClientWebSocket> OpenWebSocketAsync(
            Uri uri,
            IReadOnlyList<KeyValuePair<string, string>> headers,
            IReadOnlyList<string> subProtocols,
            CancellationToken cancellationToken);

        Task<CaptureEgressTunnel> OpenTunnelAsync(OriginAuthority authority, CancellationToken cancellationToken);
    }

    internal interface IDirectCaptureEgress : ICaptureEgress
    {
        Task<CaptureEgressTunnel> OpenTunnelAsync(string host, int port, CancellationToken cancellationToken);
    }

    internal static class WebSocketEgress
    {
        internal static async Task<ClientWebSocket> OpenAsync(
            HttpMessageInvoker invoker,
            Uri uri,
            IReadOnlyList<KeyValuePair<string, string>> headers,
            IReadOnlyList<string> subProtocols,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(invoker);
            ArgumentNullException.ThrowIfNull(uri);
            ClientWebSocket webSocket = Create(headers, subProtocols);
            try
            {
                await webSocket.ConnectAsync(uri, invoker, cancellationToken).ConfigureAwait(false);
                return webSocket;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                throw new CaptureWebSocketConnectException(webSocket, exception);
            }
        }

        internal static async Task<ClientWebSocket> OpenDirectAsync(
            Uri uri,
            IReadOnlyList<KeyValuePair<string, string>> headers,
            IReadOnlyList<string> subProtocols,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(uri);
            ClientWebSocket webSocket = Create(headers, subProtocols);
            webSocket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            webSocket.Options.Proxy = null;
            try
            {
                await webSocket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
                return webSocket;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                throw new CaptureWebSocketConnectException(webSocket, exception);
            }
        }

        private static ClientWebSocket Create(
            IReadOnlyList<KeyValuePair<string, string>> headers,
            IReadOnlyList<string> subProtocols)
        {
            var webSocket = new ClientWebSocket();
            webSocket.Options.CollectHttpResponseDetails = true;
            foreach (KeyValuePair<string, string> header in headers ?? Array.Empty<KeyValuePair<string, string>>())
            {
                webSocket.Options.SetRequestHeader(header.Key, header.Value);
            }
            foreach (string protocol in subProtocols ?? Array.Empty<string>())
            {
                webSocket.Options.AddSubProtocol(protocol);
            }
            return webSocket;
        }
    }

    internal sealed class CaptureWebSocketConnectException : IOException
    {
        internal CaptureWebSocketConnectException(ClientWebSocket webSocket, Exception innerException)
            : base("The WebSocket connection could not be opened.", innerException)
        {
            WebSocket = webSocket;
        }

        internal ClientWebSocket WebSocket { get; }
    }

    internal sealed class CaptureEgressTunnel : IDisposable, IAsyncDisposable
    {
        private Stream _stream;
        private IDisposable _lease;

        internal CaptureEgressTunnel(Stream stream, IDisposable lease = null)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _lease = lease;
        }

        internal Stream Stream => _stream ?? throw new ObjectDisposedException(nameof(CaptureEgressTunnel));

        public void Dispose()
        {
            Stream stream = Interlocked.Exchange(ref _stream, null);
            IDisposable lease = Interlocked.Exchange(ref _lease, null);
            try
            {
                stream?.Dispose();
            }
            finally
            {
                lease?.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            Stream stream = Interlocked.Exchange(ref _stream, null);
            IDisposable lease = Interlocked.Exchange(ref _lease, null);
            try
            {
                if (stream != null)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                lease?.Dispose();
            }
        }
    }

    internal sealed class GatewayLoopGuard
    {
        private readonly object _gate = new();
        private readonly HashSet<IPAddress> _localAddresses;
        private readonly List<IPEndPoint> _listeners = new();

        internal GatewayLoopGuard(IPAddress listenAddress, int listenPort)
        {
            ArgumentNullException.ThrowIfNull(listenAddress);
            _localAddresses = GetLocalAddresses();
            AddListener(listenAddress, listenPort);
        }

        internal void AddListener(IPAddress address, int port)
        {
            ArgumentNullException.ThrowIfNull(address);
            if (port is <= 0 or > IPEndPoint.MaxPort)
            {
                throw new ArgumentOutOfRangeException(nameof(port));
            }
            lock (_gate)
            {
                _listeners.Add(new(Normalize(address), port));
            }
        }

        internal bool IsLoop(IPEndPoint remote)
        {
            if (remote == null)
            {
                return true;
            }
            IPAddress address = Normalize(remote.Address);
            lock (_gate)
            {
                foreach (IPEndPoint listener in _listeners)
                {
                    if (listener.Port != remote.Port)
                    {
                        continue;
                    }
                    if (listener.Address.Equals(IPAddress.Any) || listener.Address.Equals(IPAddress.IPv6Any))
                    {
                        if (_localAddresses.Contains(address) || IPAddress.IsLoopback(address))
                        {
                            return true;
                        }
                    }
                    else if (listener.Address.Equals(address))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static HashSet<IPAddress> GetLocalAddresses()
        {
            var addresses = new HashSet<IPAddress>();
            addresses.Add(IPAddress.Loopback);
            addresses.Add(IPAddress.IPv6Loopback);
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (UnicastIPAddressInformation item in adapter.GetIPProperties().UnicastAddresses)
                {
                    addresses.Add(Normalize(item.Address));
                }
            }
            return addresses;
        }

        private static IPAddress Normalize(IPAddress address) =>
            address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }
}
