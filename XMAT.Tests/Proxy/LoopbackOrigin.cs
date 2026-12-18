// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace XMAT.Tests.Proxy
{
    internal sealed record ObservedRequest(
        string Method,
        string Path,
        IReadOnlyDictionary<string, string> Headers,
        byte[] Body,
        IPEndPoint RemoteEndPoint);

    // HTTP (or HTTPS with a self-signed certificate) origin on a loopback ephemeral port
    // that records every request it receives.
    internal sealed class LoopbackOrigin : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly ConcurrentQueue<ObservedRequest> _requests;
        private readonly X509Certificate2 _certificate;
        private readonly bool _ownsCertificate;
        private readonly string _authorityHost;

        public int Port { get; }
        public IReadOnlyCollection<ObservedRequest> Requests => _requests;

        private LoopbackOrigin(
            IHost host,
            int port,
            ConcurrentQueue<ObservedRequest> requests,
            X509Certificate2 certificate,
            bool ownsCertificate,
            IPAddress address)
        {
            _host = host;
            Port = port;
            _requests = requests;
            _certificate = certificate;
            _ownsCertificate = ownsCertificate;
            _authorityHost = address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{address}]"
                : address.ToString();
        }

        public string Url(string pathAndQuery) =>
            $"{(_certificate == null ? "http" : "https")}://{_authorityHost}:{Port}{pathAndQuery}";

        public static async Task<LoopbackOrigin> StartAsync(
            Func<HttpContext, Task> respond = null,
            bool useTls = false,
            IPAddress listenAddress = null,
            bool useWebSockets = false,
            bool useHttp3 = false,
            X509Certificate2 certificate = null,
            int? maxRequestHeadersTotalSize = null,
            int? maxRequestLineSize = null)
        {
            if (useHttp3 && !useTls)
                throw new ArgumentException("HTTP/3 requires TLS.", nameof(useTls));
            if (!useTls && certificate != null)
                throw new ArgumentException("A certificate requires TLS.", nameof(certificate));

            IPAddress address = listenAddress ?? IPAddress.Loopback;
            int port = 0;
            if (useHttp3 && listenAddress == null)
            {
                using var reservation = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
                {
                    DualMode = true
                };
                reservation.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                port = ((IPEndPoint)reservation.LocalEndPoint).Port;
            }
            var requests = new ConcurrentQueue<ObservedRequest>();
            bool ownsCertificate = useTls && certificate == null;
            certificate = useTls ? certificate ?? ProxyTestHarness.CreateCertificate() : null;
            IHost host = Host.CreateDefaultBuilder()
                .ConfigureWebHostDefaults(web =>
                {
                    web.ConfigureKestrel(o =>
                    {
                        if (maxRequestHeadersTotalSize is int headerLimit)
                            o.Limits.MaxRequestHeadersTotalSize = headerLimit;
                        if (maxRequestLineSize is int lineLimit)
                            o.Limits.MaxRequestLineSize = lineLimit;

                        void ConfigureListener(ListenOptions listen)
                        {
                            if (useHttp3)
                                listen.Protocols = HttpProtocols.Http3;
                            if (certificate != null)
                            {
                                listen.UseHttps(certificate);
                            }
                        }

                        // QUIC does not retry the other address family when localhost resolves
                        // to an address that does not match the listener's IP filter.
                        if (useHttp3 && listenAddress == null)
                            o.ListenLocalhost(port, ConfigureListener);
                        else
                            o.Listen(address, 0, ConfigureListener);
                    });
                    web.Configure(app =>
                    {
                        if (useWebSockets)
                            app.UseWebSockets();
                        app.Run(async context =>
                        {
                            using var buffer = new MemoryStream();
                            await context.Request.Body.CopyToAsync(buffer);
                            requests.Enqueue(new ObservedRequest(
                                context.Request.Method,
                                context.Request.Path + context.Request.QueryString,
                                context.Request.Headers.ToDictionary(
                                    h => h.Key,
                                    h => h.Value.ToString(),
                                    StringComparer.OrdinalIgnoreCase),
                                buffer.ToArray(),
                                new IPEndPoint(context.Connection.RemoteIpAddress, context.Connection.RemotePort)));

                            if (respond != null)
                            {
                                await respond(context);
                            }
                            else
                            {
                                await context.Response.WriteAsync("origin-ok");
                            }
                        });
                    });
                })
                .Build();

            await host.StartAsync();
            var addresses = host.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>();
            return new LoopbackOrigin(
                host,
                addresses.Addresses.Select(value => new Uri(value).Port).Distinct().Single(),
                requests,
                certificate,
                ownsCertificate,
                address);
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            if (_ownsCertificate)
                _certificate?.Dispose();
        }
    }
}
