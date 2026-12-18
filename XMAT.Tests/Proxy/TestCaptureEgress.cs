// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using XMAT.DataAbstractionLayer;

namespace XMAT.WebServiceCapture.Proxy
{
    internal sealed class BorrowedHttpClientEgress : IDirectCaptureEgress
    {
        private readonly HttpClient _client;

        internal BorrowedHttpClientEgress(HttpClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }

        public EgressProvenance Provenance => EgressProvenance.Direct;
        public TimeSpan Timeout => _client.Timeout;

        public bool IsGatewayLoop(IEnumerable<string> via)
        {
            _ = via;
            return false;
        }

        public Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            HttpCompletionOption completionOption,
            CancellationToken cancellationToken) => _client.SendAsync(request, completionOption, cancellationToken);

        public Task<ClientWebSocket> OpenWebSocketAsync(
            Uri uri,
            IReadOnlyList<KeyValuePair<string, string>> headers,
            IReadOnlyList<string> subProtocols,
            CancellationToken cancellationToken) =>
            WebSocketEgress.OpenAsync(_client, uri, headers, subProtocols, cancellationToken);

        public async Task<CaptureEgressTunnel> OpenTunnelAsync(
            OriginAuthority authority,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(authority);
            return await OpenTunnelAsync(authority.Host, authority.Port, cancellationToken).ConfigureAwait(false);
        }

        public async Task<CaptureEgressTunnel> OpenTunnelAsync(
            string host,
            int port,
            CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(host);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            bool connected = false;
            try
            {
                await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                connected = true;
                return new CaptureEgressTunnel(stream);
            }
            finally
            {
                if (!connected)
                {
                    socket.Dispose();
                }
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class PassiveCaptureEgress : ICaptureEgress
    {
        internal static PassiveCaptureEgress Instance { get; } = new();

        public EgressProvenance Provenance => EgressProvenance.Direct;
        public TimeSpan Timeout => TimeSpan.FromSeconds(100);

        public bool IsGatewayLoop(IEnumerable<string> via)
        {
            _ = via;
            return false;
        }

        public Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            HttpCompletionOption completionOption,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ClientWebSocket> OpenWebSocketAsync(
            Uri uri,
            IReadOnlyList<KeyValuePair<string, string>> headers,
            IReadOnlyList<string> subProtocols,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CaptureEgressTunnel> OpenTunnelAsync(
            OriginAuthority authority,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
