// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Quic;
using System.Net.Security;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ProxyPortAllocationTests
    {
        [Fact]
        public async Task AvailableProxyPortRejectsAnActiveQuicClientPort()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var certificate = ProxyTestHarness.CreateCertificate();
            var protocol = new SslApplicationProtocol("xmat-port-allocation-test");
            await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    DefaultCloseErrorCode = 0,
                    DefaultStreamErrorCode = 0,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        ApplicationProtocols = new List<SslApplicationProtocol> { protocol }
                    }
                })
            }, timeout.Token);
            Task<QuicConnection> accepting = listener.AcceptConnectionAsync(timeout.Token).AsTask();
            await using var client = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = 0,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
                    RemoteCertificateValidationCallback = (_, _, _, _) => true
                }
            }, timeout.Token);
            await using var server = await accepting;
            int occupiedPort = client.LocalEndPoint.Port;
            bool firstCandidate = true;

            int selectedPort = ProxyTestHarness.GetAvailableProxyPort(() =>
            {
                if (!firstCandidate)
                    return ProxyTestHarness.GetAvailableProxyPort();
                firstCandidate = false;
                return occupiedPort;
            });

            Assert.NotEqual(occupiedPort, selectedPort);
        }
    }
}
