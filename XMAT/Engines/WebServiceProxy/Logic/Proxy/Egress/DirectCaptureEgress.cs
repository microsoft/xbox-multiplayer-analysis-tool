// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;

namespace XMAT.WebServiceCapture.Proxy
{
    internal sealed class DirectCaptureEgress : IDirectCaptureEgress
    {
        private readonly HttpClient _client;

        internal DirectCaptureEgress(HttpMessageHandler handler = null)
        {
            handler ??= CreateHandler();
            _client = new HttpClient(handler);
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
            WebSocketEgress.OpenDirectAsync(uri, headers, subProtocols, cancellationToken);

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

        public ValueTask DisposeAsync()
        {
            _client.Dispose();
            return ValueTask.CompletedTask;
        }

        internal static HttpClientHandler CreateHandler() => new()
        {
            UseProxy = false,
            Proxy = null,
            UseCookies = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
    }
}
