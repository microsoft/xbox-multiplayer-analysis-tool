// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    // Runs the real forward-proxy pipeline in-process on a loopback ephemeral port.
    // Needs no WPF, dialogs or user certificate store, so it also serves as a
    // building block for headless-capture tests.
    internal sealed class ProxyTestHarness : IAsyncDisposable
    {
        private readonly IHost _forwardHost;
        private readonly InterceptedHttpHost _intercepted;
        private readonly HttpClient _upstream;
        private readonly ICaptureEgress _egress;
        private readonly X509Certificate2 _certificate;

        public WebServiceProxy Proxy { get; }
        public ProxyRequestBufferBudget RequestBufferBudget { get; }
        public ForwardProxyConnectionHandler ConnectionHandler { get; }
        public int Port { get; }
        public ConcurrentQueue<ClientRequest> CapturedRequests { get; } = new();
        public ConcurrentQueue<ServerResponse> CapturedResponses { get; } = new();
        public ConcurrentQueue<ClientProcessContext> CapturedRequestProcessContexts { get; } = new();
        public ConcurrentQueue<ClientProcessContext> CapturedResponseProcessContexts { get; } = new();
        public ConcurrentQueue<ClientProcessContext> CapturedSslProcessContexts { get; } = new();

        private ProxyTestHarness(
            WebServiceProxy proxy,
            IHost forwardHost,
            InterceptedHttpHost intercepted,
            HttpClient upstream,
            ICaptureEgress egress,
            X509Certificate2 certificate,
            ProxyRequestBufferBudget requestBufferBudget,
            ForwardProxyConnectionHandler connectionHandler,
            int port)
        {
            Proxy = proxy;
            _forwardHost = forwardHost;
            _intercepted = intercepted;
            _upstream = upstream;
            _egress = egress;
            _certificate = certificate;
            RequestBufferBudget = requestBufferBudget;
            ConnectionHandler = connectionHandler;
            Port = port;
        }

        // Pass a proxy that a capture controller has already initialized to host its
        // production policy wiring; otherwise a fresh proxy is used.
        public static async Task<ProxyTestHarness> StartAsync(
            WebServiceProxy proxy = null,
            ProxyRequestReadPolicy requestPolicy = null,
            ProxyRequestBufferBudget requestBufferBudget = null,
            bool registerRequestReader = true,
            Action<int, LogLevel, string> logObserver = null,
            HttpMessageHandler upstreamHandler = null,
            Action<IConnectionBuilder> configureListen = null,
            ICaptureEgress egress = null,
            IPAddress listenAddress = null)
        {
            if (upstreamHandler != null && egress != null)
            {
                throw new ArgumentException("Choose either an upstream handler or an egress.", nameof(egress));
            }
            X509Certificate2 certificate = CreateCertificate();
            proxy ??= new WebServiceProxy();
            proxy.Reset();
            if (registerRequestReader)
            {
                requestPolicy ??= ProxyRequestReadPolicy.Default;
                requestBufferBudget ??= new ProxyRequestBufferBudget(requestPolicy);
            }
            else
            {
                if (requestPolicy != null || requestBufferBudget != null)
                {
                    throw new ArgumentException(
                        "Request policy and budget overrides require registerRequestReader.",
                        nameof(registerRequestReader));
                }

                // Mirror ForwardProxyConnectionHandler's production fallback.
                requestPolicy = ProxyRequestReadPolicy.Default;
                requestBufferBudget = ProxyRequestBufferBudget.Shared;
            }

            var tunnels = new InterceptedTunnelRegistry();
            HttpClient upstream = egress == null
                ? new HttpClient(upstreamHandler ?? WebServiceProxy.CreateDirectHandler())
                : null;
            egress ??= new BorrowedHttpClientEgress(upstream);
            var logger = new Logger();
            var application = new InterceptedProxyApplication(
                proxy,
                egress,
                tunnels,
                requestReadPolicy: requestPolicy,
                requestBufferBudget: requestBufferBudget,
                logObserver: logObserver);
            var intercepted = new InterceptedHttpHost(
                (_, _, _, _) => certificate,
                application.InvokeAsync,
                application.RawHttp1Requests,
                application.RequestReadPolicy);
            await intercepted.StartAsync(CancellationToken.None);

            IHost forwardHost = Host.CreateDefaultBuilder()
                .ConfigureWebHostDefaults(web =>
                {
                    web.ConfigureKestrel(o => o.Listen(listenAddress ?? IPAddress.Loopback, 0, l =>
                    {
                        configureListen?.Invoke(l);
                        l.UseConnectionHandler<ForwardProxyConnectionHandler>();
                    }));
                    web.ConfigureServices(s =>
                    {
                        s.AddSingleton(egress);
                        s.AddSingleton(intercepted);
                        s.AddSingleton(tunnels);
                        s.AddSingleton(logger);
                        s.AddSingleton(proxy);
                        if (registerRequestReader)
                        {
                            WebServiceProxy
                                .AddRequestReaderServices(
                                    s,
                                    requestPolicy,
                                    requestBufferBudget);
                        }
                        s.AddSingleton<ForwardProxyConnectionHandler>();
                    });
                    web.Configure(_ => { });
                })
                .Build();
            await forwardHost.StartAsync();

            var addresses = forwardHost.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>();
            int port = new Uri(addresses.Addresses.Single()).Port;
            proxy.SetListenEndpoint(listenAddress ?? IPAddress.Loopback, port);

            ForwardProxyConnectionHandler connectionHandler =
                forwardHost.Services
                    .GetRequiredService<
                        ForwardProxyConnectionHandler>();
            var harness = new ProxyTestHarness(
                proxy,
                forwardHost,
                intercepted,
                upstream,
                egress,
                certificate,
                connectionHandler
                    .RequestBufferBudget,
                connectionHandler,
                port);
            proxy.ReceivedWebRequest += (_, args) =>
            {
                harness.CapturedRequests.Enqueue(args.Request);
                harness.CapturedRequestProcessContexts.Enqueue(args.ProcessContext);
            };
            proxy.ReceivedSslConnectionRequest += (_, args) => harness.CapturedSslProcessContexts.Enqueue(
                args.ProcessContext);
            proxy.ReceivedWebResponse += (_, args) =>
            {
                harness.CapturedResponses.Enqueue(args.Response);
                harness.CapturedResponseProcessContexts.Enqueue(args.ProcessContext);
            };
            return harness;
        }

        // HttpClient that sends all traffic through the proxy under test.
        public HttpClient CreateClient() => new(new HttpClientHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{Port}"),
            UseProxy = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        });

        // The proxy's upstream timeout: its wait for response headers and for each body read.
        // Set it before the first request.
        public TimeSpan UpstreamTimeout
        {
            get => (_upstream ?? throw new InvalidOperationException("The harness uses an injected egress.")).Timeout;
            set => (_upstream ??
                throw new InvalidOperationException("The harness uses an injected egress.")).Timeout = value;
        }

        public async ValueTask DisposeAsync()
        {
            await _forwardHost.StopAsync();
            _forwardHost.Dispose();
            Proxy.SetListenEndpoint(null, 0);
            await _intercepted.DisposeAsync();
            await _egress.DisposeAsync();
            _upstream?.Dispose();
            _certificate.Dispose();
        }

        // Keep listeners outside Windows' default ephemeral client-port range between restarts.
        internal static int GetAvailableProxyPort()
            => GetAvailableProxyPort(() => RandomNumberGenerator.GetInt32(1024, 49152));

        internal static int GetAvailableProxyPort(Func<int> nextCandidate)
        {
            var candidates = new HashSet<int>();
            SocketException lastConflict = null;
            while (candidates.Count < 32)
            {
                // Avoid recycling one transport's port-zero choices when the other rejects them.
                int port = nextCandidate();
                if (!candidates.Add(port))
                    continue;

                using var listener = new TcpListener(IPAddress.Any, port)
                {
                    ExclusiveAddressUse = true
                };
                using var udp = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
                {
                    // MsQuic's dual-stack client bindings can coexist with an IPv4-only probe.
                    DualMode = true,
                    ExclusiveAddressUse = true
                };
                try
                {
                    listener.Start();
                    udp.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                    return port;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                {
                    lastConflict = ex;
                }
            }
            throw new IOException(
                $"Could not find a proxy port available for both TCP and UDP. Checked ports: {string.Join(", ", candidates)}.",
                lastConflict);
        }

        internal static X509Certificate2 CreateCertificate()
        {
            using RSA rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(30));
            return X509CertificateLoader.LoadPkcs12(
                certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
        }
    }
}
