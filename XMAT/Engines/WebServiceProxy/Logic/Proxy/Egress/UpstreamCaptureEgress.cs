// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;

namespace XMAT.WebServiceCapture.Proxy
{
    internal sealed class UpstreamCaptureEgress : ICaptureEgress
    {
        private const int MaximumActiveOperations = 64;
        private const int MaximumConnectResponseBytes = 64 * 1024;
        private const int MaximumInterimResponses = 8;
        private readonly UpstreamGatewayConfiguration _configuration;
        private readonly GatewayCredentialSnapshot _credential;
        private readonly GatewayConnector _connector;
        private readonly GatewayCapacity _capacity = new(MaximumActiveOperations);
        private readonly HttpClient _client;
        private readonly string _gatewayMarker = GatewayHopPolicy.CreateMarker();

        internal UpstreamCaptureEgress(
            UpstreamGatewayConfiguration configuration,
            GatewayCredentialSnapshot credential,
            GatewayLoopGuard loopGuard,
            Func<X509ChainPolicy> certificateChainPolicy = null)
        {
            _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            if (_configuration.Authentication == GatewayAuthenticationKind.Basic && credential == null)
            {
                throw new ArgumentNullException(nameof(credential));
            }
            if (_configuration.Authentication == GatewayAuthenticationKind.None && credential != null)
            {
                throw new ArgumentException("Credentials were supplied for an unauthenticated gateway.", nameof(credential));
            }
            if (credential != null &&
                (credential.Descriptor.Id != configuration.CredentialId ||
                    credential.Descriptor.Authentication != GatewayAuthenticationKind.Basic ||
                    !string.Equals(
                        credential.Descriptor.Endpoint,
                        configuration.Endpoint.Display,
                        StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("The credential is bound to another gateway.", nameof(credential));
            }
            if (credential != null &&
                (credential.UserName.Contains(':') ||
                    credential.UserName.Any(character => char.IsControl(character) || character > byte.MaxValue) ||
                    !FitsLatin1(credential.Password)))
            {
                throw new ArgumentException("The gateway credential material is invalid.", nameof(credential));
            }

            _credential = credential;
            _connector = new GatewayConnector(configuration.Endpoint, loopGuard, certificateChainPolicy);
            var handler = new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = new FixedGatewayProxy(
                    configuration.Endpoint.Uri,
                    CreateCredentials(configuration.Endpoint, credential)),
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(configuration.ConnectTimeoutSeconds),
                ConnectCallback = _connector.ConnectAsync,
                MaxConnectionsPerServer = MaximumActiveOperations,
            };
            if (certificateChainPolicy != null)
            {
                handler.SslOptions = new SslClientAuthenticationOptions
                {
                    CertificateChainPolicy = certificateChainPolicy(),
                };
            }
            _client = new HttpClient(new GatewayCapacityHandler(
                _capacity,
                configuration.Endpoint,
                _gatewayMarker,
                handler));
        }

        private static bool FitsLatin1(ReadOnlySpan<char> value)
        {
            foreach (char character in value)
            {
                if (character > byte.MaxValue)
                {
                    return false;
                }
            }
            return true;
        }

        public EgressProvenance Provenance => EgressProvenance.Upstream;
        public TimeSpan Timeout => _client.Timeout;

        public bool IsGatewayLoop(IEnumerable<string> via) => GatewayHopPolicy.IsLoop(via, _gatewayMarker);

        public async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            HttpCompletionOption completionOption,
            CancellationToken cancellationToken)
        {
            try
            {
                return await _client.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                cancellationToken.IsCancellationRequested && !ExceptionUtilities.IsFatal(exception))
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && ContainsDeadline(exception))
            {
                throw new GatewayEgressException(GatewayEgressFailure.Deadline, exception);
            }
            catch (HttpRequestException exception) when (
                exception.HttpRequestError == HttpRequestError.ProxyTunnelError)
            {
                throw new GatewayEgressException(
                    exception.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                        ? GatewayEgressFailure.AuthenticationRequired
                        : GatewayEgressFailure.Refused,
                    exception);
            }
            catch (HttpRequestException exception) when (exception.StatusCode.HasValue)
            {
                throw new GatewayEgressException(GatewayEgressFailure.Refused, exception);
            }
            catch (HttpRequestException exception) when (!GatewayFailureDiagnostic.TryGet(exception, out _))
            {
                throw new GatewayEgressException(GatewayEgressFailure.ConnectFailed, exception);
            }
            catch (Exception exception) when (
                !GatewayFailureDiagnostic.TryGet(exception, out _) &&
                (exception is AuthenticationException or IOException or SocketException))
            {
                throw new GatewayEgressException(GatewayEgressFailure.ConnectFailed, exception);
            }
        }

        public async Task<ClientWebSocket> OpenWebSocketAsync(
            Uri uri,
            IReadOnlyList<KeyValuePair<string, string>> headers,
            IReadOnlyList<string> subProtocols,
            CancellationToken cancellationToken)
        {
            try
            {
                return await WebSocketEgress.OpenAsync(
                    _client,
                    uri,
                    headers,
                    subProtocols,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (CaptureWebSocketConnectException exception)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    exception.WebSocket?.Dispose();
                    throw new OperationCanceledException(cancellationToken);
                }
                if (IsOriginHandshakeResponse(exception.WebSocket))
                {
                    throw;
                }
                if (GatewayFailureDiagnostic.TryGet(exception, out _))
                {
                    throw;
                }
                HttpRequestException proxyTunnel = FindProxyTunnelFailure(exception);
                if (proxyTunnel != null)
                {
                    throw new CaptureWebSocketConnectException(
                        exception.WebSocket,
                        new GatewayEgressException(
                            proxyTunnel.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                                ? GatewayEgressFailure.AuthenticationRequired
                                : GatewayEgressFailure.Refused,
                            proxyTunnel));
                }
                HttpStatusCode? failureStatus = FindStatusCode(exception);
                GatewayEgressFailure failure;
                if (ContainsDeadline(exception))
                {
                    failure = GatewayEgressFailure.Deadline;
                }
                else
                {
                    failure =
                        failureStatus.HasValue ? GatewayEgressFailure.Refused : GatewayEgressFailure.ConnectFailed;
                }
                throw new CaptureWebSocketConnectException(
                    exception.WebSocket,
                    new GatewayEgressException(failure, exception.InnerException));
            }
        }

        public async Task<CaptureEgressTunnel> OpenTunnelAsync(
            OriginAuthority authority,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(authority);
            if (_configuration.Endpoint.Matches(authority.Host, authority.Port))
            {
                throw new GatewayEgressException(GatewayEgressFailure.LoopDetected);
            }
            if (!_capacity.TryEnter(out IDisposable lease))
            {
                throw new GatewayEgressException(GatewayEgressFailure.CapacityExceeded);
            }

            Stream stream = null;
            bool handedOff = false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(_configuration.ConnectTimeoutSeconds));
            try
            {
                stream = await _connector.ConnectGatewayStreamAsync(deadline.Token).ConfigureAwait(false);
                await WriteConnectRequestAsync(stream, authority, deadline.Token).ConfigureAwait(false);
                ReadOnlyMemory<byte> overread =
                    await ReadConnectResponseAsync(stream, deadline.Token).ConfigureAwait(false);
                if (!overread.IsEmpty)
                {
                    stream = new PrefixReadStream(overread, stream);
                }
                var tunnel = new CaptureEgressTunnel(stream, lease);
                handedOff = true;
                return tunnel;
            }
            catch (OperationCanceledException exception) when (
                deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new GatewayEgressException(GatewayEgressFailure.Deadline, exception);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (GatewayEgressException)
            {
                throw;
            }
            catch (Exception exception) when (
                !ExceptionUtilities.IsFatal(exception) &&
                (exception is AuthenticationException or IOException or SocketException))
            {
                throw new GatewayEgressException(GatewayEgressFailure.ConnectFailed, exception);
            }
            finally
            {
                if (!handedOff)
                {
                    stream?.Dispose();
                    lease.Dispose();
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _capacity.Dispose();
            _client.Dispose();
            _credential?.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task WriteConnectRequestAsync(
            Stream stream,
            OriginAuthority authority,
            CancellationToken cancellationToken)
        {
            byte[] requestBytes = CreateConnectRequest(authority);
            try
            {
                await stream.WriteAsync(requestBytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(requestBytes);
            }
        }

        private byte[] CreateConnectRequest(OriginAuthority authority)
        {
            string head =
                $"CONNECT {authority.Authority} HTTP/1.1\r\n" + $"Host: {authority.Authority}\r\n" +
                "Proxy-Connection: Keep-Alive\r\n" +
                $"Via: 1.1 {_gatewayMarker}\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            if (_credential == null)
            {
                byte[] anonymous = new byte[headBytes.Length + 2];
                headBytes.CopyTo(anonymous, 0);
                "\r\n"u8.CopyTo(anonymous.AsSpan(headBytes.Length));
                CryptographicOperations.ZeroMemory(headBytes);
                return anonymous;
            }

            int characterCount = _credential.UserName.Length + 1 + _credential.Password.Length;
            char[] characters = new char[characterCount];
            byte[] clear = new byte[Encoding.Latin1.GetMaxByteCount(characterCount)];
            char[] encoded = null;
            try
            {
                _credential.UserName.AsSpan().CopyTo(characters);
                characters[_credential.UserName.Length] = ':';
                _credential.Password.CopyTo(characters.AsSpan(_credential.UserName.Length + 1));
                int clearBytes = Encoding.Latin1.GetBytes(characters.AsSpan(0, characterCount), clear);
                int encodedCharacters = checked((clearBytes + 2) / 3 * 4);
                encoded = new char[encodedCharacters];
                if (!Convert.TryToBase64Chars(clear.AsSpan(0, clearBytes), encoded, out int written) ||
                    written != encodedCharacters)
                {
                    throw new InvalidOperationException("The gateway credential could not be encoded.");
                }

                ReadOnlySpan<byte> prefix = "Proxy-Authorization: Basic "u8;
                ReadOnlySpan<byte> suffix = "\r\n\r\n"u8;
                byte[] request = new byte[headBytes.Length + prefix.Length + encodedCharacters + suffix.Length];
                int offset = 0;
                headBytes.CopyTo(request, offset);
                offset += headBytes.Length;
                prefix.CopyTo(request.AsSpan(offset));
                offset += prefix.Length;
                Encoding.ASCII.GetBytes(
                    encoded.AsSpan(0, encodedCharacters),
                    request.AsSpan(offset, encodedCharacters));
                offset += encodedCharacters;
                suffix.CopyTo(request.AsSpan(offset));
                return request;
            }
            finally
            {
                Array.Clear(characters, 0, characterCount);
                CryptographicOperations.ZeroMemory(clear);
                if (encoded != null)
                {
                    Array.Clear(encoded);
                }
                CryptographicOperations.ZeroMemory(headBytes);
            }
        }

        internal static async Task<ReadOnlyMemory<byte>> ReadConnectResponseAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(MaximumConnectResponseBytes);
            int count = 0;
            int totalRead = 0;
            int interimResponses = 0;
            int searchStart = 0;
            try
            {
                while (true)
                {
                    int headerEnd = FindHeaderEnd(buffer.AsSpan(0, count), searchStart);
                    if (headerEnd < 0)
                    {
                        if (count == buffer.Length || totalRead == MaximumConnectResponseBytes)
                        {
                            throw new GatewayEgressException(GatewayEgressFailure.ResponseTooLarge);
                        }
                        searchStart = Math.Max(0, count - 3);
                        int read = await stream.ReadAsync(
                            buffer.AsMemory(
                                count,
                                Math.Min(buffer.Length - count, MaximumConnectResponseBytes - totalRead)),
                            cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            throw new GatewayEgressException(GatewayEgressFailure.InvalidResponse);
                        }
                        count += read;
                        totalRead += read;
                        continue;
                    }

                    string statusLine = ReadStatusLine(buffer.AsSpan(0, headerEnd));
                    if (!TryReadStatus(statusLine, out int status))
                    {
                        throw new GatewayEgressException(GatewayEgressFailure.InvalidResponse);
                    }
                    int bodyStart = headerEnd + 4;
                    if (status is >= 100 and < 200)
                    {
                        interimResponses++;
                        if (interimResponses > MaximumInterimResponses)
                        {
                            throw new GatewayEgressException(GatewayEgressFailure.InvalidResponse);
                        }
                        buffer.AsSpan(bodyStart, count - bodyStart).CopyTo(buffer);
                        count -= bodyStart;
                        searchStart = 0;
                        continue;
                    }
                    if (status == (int)HttpStatusCode.ProxyAuthenticationRequired)
                    {
                        throw new GatewayEgressException(GatewayEgressFailure.AuthenticationRequired);
                    }
                    if (status is < 200 or >= 300)
                    {
                        throw new GatewayEgressException(GatewayEgressFailure.Refused);
                    }

                    return bodyStart == count
                        ? ReadOnlyMemory<byte>.Empty
                        : buffer.AsMemory(bodyStart, count - bodyStart).ToArray();
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer.AsSpan(0, count));
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private static int FindHeaderEnd(ReadOnlySpan<byte> bytes, int searchStart)
        {
            for (int index = Math.Max(0, searchStart); index <= bytes.Length - 4; index++)
            {
                if (bytes[index] == '\r' && bytes[index + 1] == '\n' && bytes[index + 2] == '\r' &&
                    bytes[index + 3] == '\n')
                {
                    return index;
                }
            }
            return -1;
        }

        private static string ReadStatusLine(ReadOnlySpan<byte> header)
        {
            int end = header.IndexOf("\r\n"u8);
            return Encoding.ASCII.GetString(end < 0 ? header : header[..end]);
        }

        private static bool TryReadStatus(string line, out int status)
        {
            status = 0;
            if (line == null)
            {
                return false;
            }
            string[] parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && (parts[0] == "HTTP/1.1" || parts[0] == "HTTP/1.0") && parts[1].Length == 3 &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out status);
        }

        private static bool ContainsDeadline(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is OperationCanceledException or TimeoutException)
                {
                    return true;
                }
            }
            return false;
        }

        private static HttpStatusCode? FindStatusCode(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is HttpRequestException
                    {
                        StatusCode: HttpStatusCode status
                    })
                {
                    return status;
                }
            }
            return null;
        }

        private static HttpRequestException
            FindProxyTunnelFailure(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is HttpRequestException
                    {
                        HttpRequestError:
                            HttpRequestError.ProxyTunnelError
                    } proxyTunnel)
                {
                    return proxyTunnel;
                }
            }
            return null;
        }

        private static bool IsOriginHandshakeResponse(ClientWebSocket webSocket)
        {
            int status = webSocket == null ? 0 : (int)webSocket.HttpStatusCode;
            return status == (int)HttpStatusCode.SwitchingProtocols || status >= (int)HttpStatusCode.OK;
        }

        private static ICredentials CreateCredentials(GatewayEndpoint endpoint, GatewayCredentialSnapshot credential) =>
            credential == null ? null : new BasicGatewayCredentials(endpoint, CreateNetworkCredential(credential));

        private static NetworkCredential CreateNetworkCredential(GatewayCredentialSnapshot credential)
        {
            using var password = new SecureString();
            foreach (char character in credential.Password)
            {
                password.AppendChar(character);
            }
            password.MakeReadOnly();
            return new NetworkCredential(credential.UserName, password);
        }

        private sealed class BasicGatewayCredentials : ICredentials
        {
            private readonly GatewayEndpoint _endpoint;
            private readonly NetworkCredential _credential;

            internal BasicGatewayCredentials(GatewayEndpoint endpoint, NetworkCredential credential)
            {
                _endpoint = endpoint;
                _credential = credential;
            }

            public NetworkCredential GetCredential(Uri uri, string authType) =>
                uri != null && _endpoint.Matches(uri.Host, uri.Port) &&
                string.Equals(authType, "Basic", StringComparison.OrdinalIgnoreCase)
                    ? _credential
                    : null;
        }

        private sealed class FixedGatewayProxy : IWebProxy
        {
            private readonly Uri _endpoint;
            private readonly ICredentials _credentials;

            internal FixedGatewayProxy(Uri endpoint, ICredentials credentials)
            {
                _endpoint = endpoint;
                _credentials = credentials;
            }

            public ICredentials Credentials
            {
                get => _credentials;
                set => throw new NotSupportedException("The gateway credentials are immutable for this capture run.");
            }
            public Uri GetProxy(Uri destination) => _endpoint;
            public bool IsBypassed(Uri host) => false;
        }

        private sealed class GatewayConnector
        {
            private const int MaximumResolvedAddresses = 16;
            private readonly GatewayEndpoint _endpoint;
            private readonly GatewayLoopGuard _loopGuard;
            private readonly Func<X509ChainPolicy> _certificateChainPolicy;

            internal GatewayConnector(
                GatewayEndpoint endpoint,
                GatewayLoopGuard loopGuard,
                Func<X509ChainPolicy> certificateChainPolicy)
            {
                _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
                _loopGuard = loopGuard ?? throw new ArgumentNullException(nameof(loopGuard));
                _certificateChainPolicy = certificateChainPolicy;
            }

            internal async ValueTask<Stream> ConnectAsync(
                SocketsHttpConnectionContext context,
                CancellationToken cancellationToken)
            {
                if (!_endpoint.Matches(context.DnsEndPoint.Host, context.DnsEndPoint.Port))
                {
                    throw new GatewayEgressException(GatewayEgressFailure.ConnectFailed);
                }
                return await ConnectSocketAsync(cancellationToken).ConfigureAwait(false);
            }

            internal async Task<Stream> ConnectGatewayStreamAsync(CancellationToken cancellationToken)
            {
                Stream stream = await ConnectSocketAsync(cancellationToken).ConfigureAwait(false);
                if (!_endpoint.IsTls)
                {
                    return stream;
                }

                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                bool authenticated = false;
                try
                {
                    await tls.AuthenticateAsClientAsync(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = _endpoint.Host,
                            CertificateChainPolicy = _certificateChainPolicy?.Invoke(),
                        },
                        cancellationToken).ConfigureAwait(false);
                    authenticated = true;
                    return tls;
                }
                catch (Exception exception) when (
                    !ExceptionUtilities.IsFatal(exception) && exception is AuthenticationException or IOException)
                {
                    throw new GatewayEgressException(GatewayEgressFailure.TlsFailed, exception);
                }
                finally
                {
                    if (!authenticated)
                    {
                        tls.Dispose();
                    }
                }
            }

            private async Task<Stream> ConnectSocketAsync(CancellationToken cancellationToken)
            {
                IPAddress[] addresses;
                try
                {
                    addresses = IPAddress.TryParse(_endpoint.Host, out IPAddress literal)
                        ? [literal]
                        : await Dns.GetHostAddressesAsync(_endpoint.Host, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    !ExceptionUtilities.IsFatal(exception) && exception is SocketException or ArgumentException)
                {
                    throw new GatewayEgressException(GatewayEgressFailure.ConnectFailed, exception);
                }
                addresses = addresses.Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
                    .Distinct()
                    .Take(MaximumResolvedAddresses + 1)
                    .ToArray();
                if (addresses.Length == 0 || addresses.Length > MaximumResolvedAddresses)
                {
                    throw new GatewayEgressException(GatewayEgressFailure.ConnectFailed);
                }
                if (addresses.Any(address => _loopGuard.IsLoop(new IPEndPoint(address, _endpoint.Port))))
                {
                    throw new GatewayEgressException(GatewayEgressFailure.LoopDetected);
                }

                Exception last = null;
                foreach (IPAddress address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    bool connected = false;
                    try
                    {
                        await socket.ConnectAsync(
                            new IPEndPoint(address, _endpoint.Port),
                            cancellationToken).ConfigureAwait(false);
                        var stream = new NetworkStream(socket, ownsSocket: true);
                        connected = true;
                        return stream;
                    }
                    catch (Exception exception) when (
                        !ExceptionUtilities.IsFatal(exception) && exception is SocketException or IOException)
                    {
                        last = exception;
                    }
                    finally
                    {
                        if (!connected)
                        {
                            socket.Dispose();
                        }
                    }
                }
                throw new GatewayEgressException(GatewayEgressFailure.ConnectFailed, last);
            }
        }

        private sealed class GatewayCapacity : IDisposable
        {
            private readonly object _gate = new();
            private readonly int _capacity;
            private int _active;
            private bool _accepting = true;

            internal GatewayCapacity(int capacity)
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
                _capacity = capacity;
            }

            internal bool TryEnter(out IDisposable lease)
            {
                lock (_gate)
                {
                    if (!_accepting || _active >= _capacity)
                    {
                        lease = null;
                        return false;
                    }
                    _active++;
                    lease = new Slot(this);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _accepting = false;
                    _active = 0;
                }
            }

            private void Release()
            {
                lock (_gate)
                {
                    if (_active > 0)
                    {
                        _active--;
                    }
                }
            }

            private sealed class Slot : IDisposable
            {
                private GatewayCapacity _owner;

                internal Slot(GatewayCapacity owner)
                {
                    _owner = owner;
                }

                public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
            }
        }

        private sealed class GatewayCapacityHandler : DelegatingHandler
        {
            private readonly GatewayCapacity _capacity;
            private readonly GatewayEndpoint _endpoint;
            private readonly string _gatewayMarker;

            internal GatewayCapacityHandler(
                GatewayCapacity capacity,
                GatewayEndpoint endpoint,
                string gatewayMarker,
                HttpMessageHandler innerHandler)
                : base(innerHandler)
            {
                _capacity = capacity;
                _endpoint = endpoint;
                _gatewayMarker = gatewayMarker;
            }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                if (request.RequestUri == null || _endpoint.Matches(request.RequestUri.Host, request.RequestUri.Port) ||
                    !GatewayHopPolicy.TryMark(request, _gatewayMarker))
                {
                    throw new GatewayEgressException(GatewayEgressFailure.LoopDetected);
                }
                if (!_capacity.TryEnter(out IDisposable lease))
                {
                    throw new GatewayEgressException(GatewayEgressFailure.CapacityExceeded);
                }
                var sharedLease = new ReleaseOnceLease(lease);
                HttpResponseMessage response = null;
                bool handedOff = false;
                try
                {
                    response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    if (request.RequestUri.Scheme == Uri.UriSchemeHttp &&
                        response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired &&
                        response.Headers.ProxyAuthenticate.Any())
                    {
                        response.Dispose();
                        throw new GatewayEgressException(GatewayEgressFailure.AuthenticationRequired);
                    }
                    response.Content = new LeaseHttpContent(response.Content, sharedLease);
                    handedOff = true;
                    return response;
                }
                finally
                {
                    if (!handedOff)
                    {
                        response?.Dispose();
                        sharedLease.Dispose();
                    }
                }
            }
        }

        private sealed class LeaseHttpContent : HttpContent
        {
            private readonly HttpContent _inner;
            private readonly ReleaseOnceLease _lease;
            private readonly object _ownershipGate = new();
            private LeaseReadStream _handedOffStream;
            private int _ownershipState;

            internal LeaseHttpContent(HttpContent inner, ReleaseOnceLease lease)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _lease = lease ?? throw new ArgumentNullException(nameof(lease));
                foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
                {
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
                _inner.CopyToAsync(stream, context);

            protected override Task SerializeToStreamAsync(
                Stream stream,
                TransportContext context,
                CancellationToken cancellationToken) => _inner.CopyToAsync(stream, context, cancellationToken);

            protected override void SerializeToStream(
                Stream stream,
                TransportContext context,
                CancellationToken cancellationToken) => _inner.CopyTo(stream, context, cancellationToken);

            protected override bool TryComputeLength(out long length)
            {
                if (_inner.Headers.ContentLength is long value)
                {
                    length = value;
                    return true;
                }
                length = 0;
                return false;
            }

            protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
                HandOff(_inner.ReadAsStream(cancellationToken));

            protected override async Task<Stream>
                CreateContentReadStreamAsync()
            {
                return HandOff(await _inner.ReadAsStreamAsync().ConfigureAwait(false));
            }

            protected override async Task<Stream>
                CreateContentReadStreamAsync(CancellationToken cancellationToken)
            {
                return HandOff(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    bool disposeInner = false;
                    LeaseReadStream handedOff = null;
                    lock (_ownershipGate)
                    {
                        if (_ownershipState == 0)
                        {
                            disposeInner = true;
                        }
                        else if (_ownershipState == 1)
                        {
                            handedOff = _handedOffStream;
                            _handedOffStream = null;
                        }
                        _ownershipState = 2;
                    }
                    if (disposeInner)
                    {
                        try
                        {
                            _inner.Dispose();
                        }
                        finally
                        {
                            _lease.Dispose();
                        }
                    }
                    else
                    {
                        handedOff?.Dispose();
                    }
                }
                base.Dispose(disposing);
            }

            private Stream HandOff(Stream stream)
            {
                lock (_ownershipGate)
                {
                    if (_ownershipState != 0)
                    {
                        stream.Dispose();
                        throw new ObjectDisposedException(nameof(LeaseHttpContent));
                    }
                    _handedOffStream = new LeaseReadStream(stream, _lease);
                    _ownershipState = 1;
                    return _handedOffStream;
                }
            }
        }

        private sealed class ReleaseOnceLease : IDisposable
        {
            private IDisposable _inner;

            internal ReleaseOnceLease(IDisposable inner)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _inner, null)?.Dispose();
            }
        }

        private sealed class LeaseReadStream : Stream
        {
            private Stream _inner;
            private readonly ReleaseOnceLease _lease;

            internal LeaseReadStream(Stream inner, ReleaseOnceLease lease)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _lease = lease ?? throw new ArgumentNullException(nameof(lease));
            }

            public override bool CanRead => Volatile.Read(ref _inner)?.CanRead == true;

            public override bool CanSeek => Volatile.Read(ref _inner)?.CanSeek == true;

            public override bool CanWrite => Volatile.Read(ref _inner)?.CanWrite == true;

            public override long Length => Inner.Length;

            public override long Position
            {
                get => Inner.Position;
                set => Inner.Position = value;
            }

            public override void Flush() => Inner.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken) => Inner.FlushAsync(cancellationToken);

            public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);

            public override int Read(Span<byte> buffer) => Inner.Read(buffer);

            public override Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken) => Inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default) => Inner.ReadAsync(buffer, cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => Inner.Seek(offset, origin);

            public override void SetLength(long value) => Inner.SetLength(value);

            public override void Write(byte[] buffer, int offset, int count) => Inner.Write(buffer, offset, count);

            public override void Write(ReadOnlySpan<byte> buffer) => Inner.Write(buffer);

            public override Task WriteAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken) => Inner.WriteAsync(buffer, offset, count, cancellationToken);

            public override ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default) => Inner.WriteAsync(buffer, cancellationToken);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try
                    {
                        Interlocked.Exchange(ref _inner, null)?.Dispose();
                    }
                    finally
                    {
                        _lease.Dispose();
                    }
                }
                base.Dispose(disposing);
            }

            public override async ValueTask DisposeAsync()
            {
                Stream inner = Interlocked.Exchange(ref _inner, null);
                try
                {
                    if (inner != null)
                    {
                        await inner.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _lease.Dispose();
                    await base.DisposeAsync().ConfigureAwait(false);
                    GC.SuppressFinalize(this);
                }
            }

            private Stream Inner =>
                Volatile.Read(ref _inner) ?? throw new ObjectDisposedException(nameof(LeaseReadStream));
        }

    }
}
