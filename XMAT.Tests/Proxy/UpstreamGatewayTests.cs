// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using XMAT.Operations;
using XMAT.Tests.Replay;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class UpstreamGatewayTests
    {
        [Theory]
        [InlineData("http://gateway.test")]
        [InlineData("http://gateway.test:")]
        [InlineData("http://gateway.test:080")]
        [InlineData("socks5://gateway.test:1080")]
        [InlineData("http://user:password@gateway.test:8080")]
        [InlineData("http://@gateway.test:8080")]
        [InlineData("http://gateway.test:8080/path")]
        [InlineData("http://gateway.test:8080\\path")]
        [InlineData("http://gateway.test:8080/./")]
        [InlineData("http://gateway.test:8080/?query")]
        [InlineData("http://gateway.test:8080?")]
        [InlineData("http://gateway.test:8080#")]
        [InlineData("http://bad_name.test:8080")]
        [InlineData("http://127.1:8080")]
        [InlineData("http://127.0.0.1.:8080")]
        [InlineData("http://0177.0.0.1:8080")]
        [InlineData("http://0x7f000001:8080")]
        [InlineData("http://0x7f.0.0.1:8080")]
        [InlineData("http://[fe80::1%12]:8080")]
        public void Endpoint_RejectsNoncanonicalOrUnsafeValues(string value)
        {
            Assert.False(GatewayEndpoint.TryCreate(value, out _));
        }

        [Fact]
        public void Configuration_RequiresHttpsForBasicAndBoundsTheDeadline()
        {
            Assert.True(GatewayEndpoint.TryCreate("http://gateway.test:80/", out GatewayEndpoint defaultPort));
            Assert.Equal("http://gateway.test:80", defaultPort.Display);
            Assert.True(GatewayEndpoint.TryCreate(defaultPort.Display, out _));

            Assert.False(UpstreamGatewayConfiguration.TryCreate(
                "http://gateway.test:8080",
                GatewayAuthenticationKind.Basic,
                Guid.NewGuid(),
                15,
                out _,
                out GatewayConfigurationFailure plaintext));
            Assert.Equal(GatewayConfigurationFailure.BasicRequiresHttps, plaintext);

            Assert.False(UpstreamGatewayConfiguration.TryCreate(
                "https://gateway.test:8443",
                GatewayAuthenticationKind.None,
                null,
                61,
                out _,
                out GatewayConfigurationFailure timeout));
            Assert.Equal(GatewayConfigurationFailure.InvalidTimeout, timeout);
            Assert.False(OriginAuthority.TryCreate("0x7f.0.0.1", 443, out _));
        }

        [Fact]
        public void CredentialStore_ProtectsSecretsAndBindsTheExactEndpoint()
        {
            using var directory = new CliTestDirectory();
            var store = new GatewayCredentialStore(Path.Join(directory.Root, "GatewayCredentials"));
            Assert.True(GatewayEndpoint.TryCreate("https://gateway.test:8443", out GatewayEndpoint endpoint));
            const string Canary = "gateway-secret-canary";

            Assert.Equal(
                GatewayCredentialFailure.None,
                store.Provision(
                    "test gateway",
                    endpoint,
                    "test-user",
                    Canary,
                    out GatewayCredentialDescriptor descriptor));
            Assert.Equal(
                GatewayCredentialFailure.None,
                store.List(out IReadOnlyList<GatewayCredentialDescriptor> credentials));
            GatewayCredentialDescriptor listed = Assert.Single(credentials);
            Assert.Equal(descriptor, listed);
            string path = Directory.GetFiles(Path.Join(directory.Root, "GatewayCredentials"), "*.credential").Single();
            Assert.True(PrivateFolder.IsPrivate(Path.Join(directory.Root, "GatewayCredentials")));
            Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(File.ReadAllBytes(path)), StringComparison.Ordinal);
            Assert.DoesNotContain(
                "test-user",
                Encoding.UTF8.GetString(File.ReadAllBytes(path)),
                StringComparison.Ordinal);

            Assert.True(GatewayEndpoint.TryCreate("https://other.test:8443", out GatewayEndpoint other));
            Assert.Equal(GatewayCredentialFailure.EndpointMismatch, store.Resolve(descriptor.Id, other, out _));
            Assert.Equal(
                GatewayCredentialFailure.None,
                store.Resolve(descriptor.Id, endpoint, out GatewayCredentialSnapshot snapshot));
            using (snapshot)
            {
                Assert.Equal(Canary, new string(snapshot.Password));
            }

            JsonNode tampered = JsonNode.Parse(File.ReadAllText(path));
            tampered["Alias"] = "changed gateway";
            File.WriteAllText(path, tampered.ToJsonString(), new UTF8Encoding(false));
            Assert.Equal(GatewayCredentialFailure.ProtectionFailed, store.Resolve(descriptor.Id, endpoint, out _));
        }

        [Fact]
        public void CredentialStoreMutexReleasesOnceAndOnlyOnItsOwningThread()
        {
            string name = @"Local\XMAT.GatewayCredentials.Test." + Guid.NewGuid().ToString("N");
            using var ready = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            GatewayCredentialStore.StoreMutex lease = null;
            Exception ownerFailure = null;
            var owner = new Thread(() =>
            {
                try
                {
                    var mutex = new Mutex(false, name);
                    Assert.True(mutex.WaitOne(TimeSpan.FromSeconds(5)));
                    lease = new GatewayCredentialStore.StoreMutex(mutex);
                    ready.Set();
                    finish.Wait(TimeSpan.FromSeconds(5));
                    lease.Dispose();
                    lease.Dispose();
                }
                catch (Exception exception)
                {
                    ownerFailure = exception;
                }
            });
            owner.Start();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));

            lease.Dispose();
            using var contender = new Mutex(false, name);
            Assert.False(contender.WaitOne(0));
            finish.Set();
            Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(ownerFailure);
            Assert.True(contender.WaitOne(TimeSpan.FromSeconds(5)));
            contender.ReleaseMutex();
            var unowned = new GatewayCredentialStore.StoreMutex(new Mutex());
            Assert.Null(Record.Exception(unowned.Dispose));
            Assert.Null(Record.Exception(unowned.Dispose));
            Assert.Equal(
                "The gateway credential store mutex could not be released.",
                GatewayCredentialStore.StoreMutex.ReleaseFailureDiagnostic);
        }

        [Fact]
        public async Task Http_UsesTheFixedGatewayAndAddsOneBoundedHopMarker()
        {
            await using var gateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(LoopbackResponse.Ok("through gateway")));
            UpstreamGatewayConfiguration configuration = Configuration(gateway.Url);
            await using var egress = new UpstreamCaptureEgress(
                configuration,
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/resource");
            using HttpResponseMessage response = await egress.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None);

            Assert.Equal("through gateway", await response.Content.ReadAsStringAsync());
            LoopbackRequest observed = Assert.Single(gateway.Requests);
            Assert.Equal("http://origin.invalid/resource", observed.Target);
            Assert.Matches("^1\\.1 xmat-[0-9a-f]{32}$", observed.Header("Via"));
        }

        [Fact]
        public async Task CapturesKeepIndependentGatewayPools()
        {
            await using var firstGateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(LoopbackResponse.Ok("first")));
            await using var secondGateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(LoopbackResponse.Ok("second")));
            await using var first = new UpstreamCaptureEgress(
                Configuration(firstGateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            await using var second = new UpstreamCaptureEgress(
                Configuration(secondGateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));

            using (HttpResponseMessage response = await first.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/first"),
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None))
            {
                Assert.Equal("first", await response.Content.ReadAsStringAsync());
            }
            using HttpResponseMessage remaining = await second.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/second"),
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None);

            Assert.Equal("second", await remaining.Content.ReadAsStringAsync());
            Assert.Single(firstGateway.Requests);
            Assert.Single(secondGateway.Requests);
        }

        [Fact]
        public async Task CapturesKeepCredentialsEndpointBoundAndIndependent()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var firstGateway = new TlsBasicGateway(certificate);
            await using var secondGateway = new TlsBasicGateway(certificate);
            Assert.True(GatewayEndpoint.TryCreate(firstGateway.Url, out GatewayEndpoint firstEndpoint));
            Assert.True(GatewayEndpoint.TryCreate(secondGateway.Url, out GatewayEndpoint secondEndpoint));
            var firstDescriptor = new GatewayCredentialDescriptor(
                Guid.NewGuid(),
                "first",
                firstEndpoint.Display,
                GatewayAuthenticationKind.Basic);
            var secondDescriptor = new GatewayCredentialDescriptor(
                Guid.NewGuid(),
                "second",
                secondEndpoint.Display,
                GatewayAuthenticationKind.Basic);
            using var firstCredential = new GatewayCredentialSnapshot(
                firstDescriptor,
                "first-user",
                "first-password".ToCharArray());
            using var secondCredential = new GatewayCredentialSnapshot(
                secondDescriptor,
                "second-user",
                "second-password".ToCharArray());
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                firstGateway.Url,
                GatewayAuthenticationKind.Basic,
                firstDescriptor.Id,
                15,
                out UpstreamGatewayConfiguration firstConfiguration,
                out _));
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                secondGateway.Url,
                GatewayAuthenticationKind.Basic,
                secondDescriptor.Id,
                15,
                out UpstreamGatewayConfiguration secondConfiguration,
                out _));
            await using var first = new UpstreamCaptureEgress(
                firstConfiguration,
                firstCredential,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                authority.Policy);
            await using var second = new UpstreamCaptureEgress(
                secondConfiguration,
                secondCredential,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                authority.Policy);

            using HttpResponseMessage firstResponse = await first.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/first"),
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None);
            using HttpResponseMessage secondResponse = await second.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/second"),
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
            LoopbackRequest[] firstRequests = await firstGateway.WaitForAuthenticationAsync();
            LoopbackRequest[] secondRequests = await secondGateway.WaitForAuthenticationAsync();
            string firstAuthorization =
                firstRequests.Single(request => request.Header("Proxy-Authorization") != null)
                    .Header("Proxy-Authorization");
            string secondAuthorization =
                secondRequests.Single(request => request.Header("Proxy-Authorization") != null)
                    .Header("Proxy-Authorization");

            Assert.Equal(
                "Basic " + Convert.ToBase64String(Encoding.Latin1.GetBytes("first-user:first-password")),
                firstAuthorization);
            Assert.Equal(
                "Basic " + Convert.ToBase64String(Encoding.Latin1.GetBytes("second-user:second-password")),
                secondAuthorization);
            Assert.NotEqual(firstAuthorization, secondAuthorization);
        }

        [Fact]
        public async Task CapturesKeepCapacityAndCancellationIndependent()
        {
            await using var firstGateway = new HoldingGateway();
            await using var secondGateway = new HoldingGateway();
            await using var first = new UpstreamCaptureEgress(
                Configuration(firstGateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            await using var second = new UpstreamCaptureEgress(
                Configuration(secondGateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            using var firstCancellation = new CancellationTokenSource();
            using var secondCancellation = new CancellationTokenSource();
            Task<HttpResponseMessage>[] firstRequests =
                Enumerable.Range(0, 64).Select(index => first.SendAsync(
                        new HttpRequestMessage(HttpMethod.Get, $"http://origin.invalid/first/{index}"),
                        HttpCompletionOption.ResponseHeadersRead,
                        firstCancellation.Token))
                    .ToArray();
            await firstGateway.WaitForConnectionsAsync(64);
            Task<HttpResponseMessage> secondRequest = second.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/second"),
                HttpCompletionOption.ResponseHeadersRead,
                secondCancellation.Token);
            await secondGateway.WaitForConnectionsAsync(1);

            await firstCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(firstRequests));
            Assert.False(secondRequest.IsCompleted);

            await secondCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondRequest);
        }

        [Fact]
        public async Task HttpsOrigin_UsesConnectAndNormalNameValidationWithTestOwnedTrust()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var origin = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("secure origin"),
                new LoopbackTls(certificate));
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Tunnel(origin.Port));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                authority.Policy);
            using var request = new HttpRequestMessage(HttpMethod.Get, origin.Origin + "/secure");
            using HttpResponseMessage response = await egress.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None);

            Assert.Equal("secure origin", await response.Content.ReadAsStringAsync());
            Assert.Equal("CONNECT", Assert.Single(gateway.Requests).Method);
            Assert.Single(origin.Requests);
        }

        [Fact]
        public async Task WssOrigin407IsNotGatewayAuthentication()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var origin = new LoopbackHttpServer(
                _ => new LoopbackResponse(
                    407,
                    "Proxy Authentication Required",
                    "Proxy-Authenticate: Basic realm=\"origin\"\r\n" + "X-Origin-Handshake: origin\r\n"),
                new LoopbackTls(certificate));
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Tunnel(origin.Port));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                authority.Policy);

            CaptureWebSocketConnectException failure =
                await Assert.ThrowsAsync<CaptureWebSocketConnectException>(
                    () => egress.OpenWebSocketAsync(
                        new Uri($"wss://127.0.0.1:{origin.Port}/socket"),
                        Array.Empty<KeyValuePair<string, string>>(),
                        Array.Empty<string>(),
                        CancellationToken.None));
            using (failure.WebSocket)
            {
                Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, failure.WebSocket.HttpStatusCode);
                Assert.False(GatewayFailureDiagnostic.TryGet(failure, out _));
            }
        }

        [Fact]
        public async Task WssPost101AcceptMismatchIsNotGatewayConnect()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var origin = new LoopbackHttpServer(
                _ => new LoopbackResponse(
                    101,
                    "Switching Protocols",
                    "Upgrade: websocket\r\n" + "Connection: Upgrade\r\n" + "Sec-WebSocket-Accept: invalid\r\n"),
                new LoopbackTls(certificate));
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Tunnel(origin.Port));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                authority.Policy);

            CaptureWebSocketConnectException failure =
                await Assert.ThrowsAsync<CaptureWebSocketConnectException>(
                    () => egress.OpenWebSocketAsync(
                        new Uri($"wss://127.0.0.1:{origin.Port}/socket"),
                        Array.Empty<KeyValuePair<string, string>>(),
                        Array.Empty<string>(),
                        CancellationToken.None));
            using (failure.WebSocket)
            {
                Assert.Equal(HttpStatusCode.SwitchingProtocols, failure.WebSocket.HttpStatusCode);
                Assert.False(GatewayFailureDiagnostic.TryGet(failure, out _));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task UntrustedOrWrongNameOriginTlsFailsWithoutASecondRoute(bool wrongName)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = wrongName
                ? authority.Issue(dnsName: "wrong-name.invalid")
                : authority.Issue(address: IPAddress.Loopback);
            Func<X509ChainPolicy> certificatePolicy = wrongName ? authority.Policy : null;
            await using var origin = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("must not be accepted"),
                new LoopbackTls(certificate));
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Tunnel(origin.Port));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                certificatePolicy);
            using var request = new HttpRequestMessage(HttpMethod.Get, origin.Origin + "/invalid-tls");

            Exception failure = await Assert.ThrowsAnyAsync<Exception>(() =>
                egress.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None));

            Assert.True(GatewayFailureDiagnostic.TryGet(failure, out GatewayFailureDiagnostic diagnostic));
            Assert.Equal(HttpStatusCode.BadGateway, diagnostic.Status);
            Assert.Equal("gateway.connect", diagnostic.Code);
            Assert.Empty(origin.Requests);
            Assert.Equal(1, origin.Connections);
            Assert.Single(gateway.Requests);
        }

        [Fact]
        public async Task OpaqueConnect_OpensGatewayBeforeReturningTunnelAndPreservesOverread()
        {
            await using var origin = new GreetingServer("greeting");
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Tunnel(origin.Port));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            Assert.True(OriginAuthority.TryCreate("opaque.example", 443, out OriginAuthority target));

            await using CaptureEgressTunnel tunnel = await egress.OpenTunnelAsync(target, CancellationToken.None);
            byte[] bytes = new byte[8];
            await tunnel.Stream.ReadExactlyAsync(bytes);

            Assert.Equal("greeting", Encoding.ASCII.GetString(bytes));
            LoopbackRequest request = Assert.Single(gateway.Requests);
            Assert.Equal("CONNECT", request.Method);
            Assert.Matches("^1\\.1 xmat-[0-9a-f]{32}$", request.Header("Via"));
        }

        [Fact]
        public async Task OpaqueConnect_ParsesCoalescedInterimAndFinalResponses()
        {
            byte[] final = "HTTP/1.1 200 Connection Established\r\n\r\nok"u8.ToArray();
            await using var gateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(new(Status: 100, Reason: "Continue", Body: final)));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            Assert.True(OriginAuthority.TryCreate("opaque.example", 443, out OriginAuthority target));

            await using CaptureEgressTunnel tunnel = await egress.OpenTunnelAsync(target, CancellationToken.None);
            byte[] greeting = new byte[2];
            await tunnel.Stream.ReadExactlyAsync(greeting);

            Assert.Equal("ok", Encoding.ASCII.GetString(greeting));
            Assert.Equal("CONNECT", Assert.Single(gateway.Requests).Method);
        }

        [Fact]
        public async Task HttpsGatewayValidatesTlsAndKeepsBasicCredentialsOnTheGatewayLeg()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var gateway = new TlsConnectGateway(certificate);
            Assert.True(GatewayEndpoint.TryCreate(gateway.Url, out GatewayEndpoint endpoint));
            var descriptor = new GatewayCredentialDescriptor(
                Guid.NewGuid(),
                "test",
                endpoint.Display,
                GatewayAuthenticationKind.Basic);
            using var credential = new GatewayCredentialSnapshot(
                descriptor,
                "proxy-user",
                "proxy-password".ToCharArray());
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                gateway.Url,
                GatewayAuthenticationKind.Basic,
                descriptor.Id,
                15,
                out UpstreamGatewayConfiguration configuration,
                out _));
            await using var egress = new UpstreamCaptureEgress(
                configuration,
                credential,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                authority.Policy);
            Assert.True(OriginAuthority.TryCreate("opaque.example", 443, out OriginAuthority target));

            await using CaptureEgressTunnel tunnel = await egress.OpenTunnelAsync(target, CancellationToken.None);
            byte[] greeting = new byte[2];
            await tunnel.Stream.ReadExactlyAsync(greeting);

            Assert.Equal("ok", Encoding.ASCII.GetString(greeting));
            LoopbackRequest request = await gateway.Request;
            Assert.Equal("CONNECT", request.Method);
            Assert.StartsWith("Basic ", request.Header("Proxy-Authorization"), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task UntrustedOrWrongNameGatewayTlsNeverContactsTheOrigin(bool wrongName)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = wrongName
                ? authority.Issue(dnsName: "wrong-name.invalid")
                : authority.Issue(address: IPAddress.Loopback);
            Func<X509ChainPolicy> certificatePolicy = wrongName ? authority.Policy : null;
            await using var origin = new GreetingServer("must-not-be-contacted");
            await using var gateway = new TlsConnectGateway(certificate);
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                certificatePolicy);
            Assert.True(OriginAuthority.TryCreate("127.0.0.1", origin.Port, out OriginAuthority target));

            Exception failure = await Assert.ThrowsAnyAsync<Exception>(
                () => egress.OpenTunnelAsync(target, CancellationToken.None));

            Assert.True(GatewayFailureDiagnostic.TryGet(failure, out GatewayFailureDiagnostic diagnostic));
            Assert.Equal("gateway.tls", diagnostic.Code);
            Assert.False(gateway.Request.IsCompleted);
            Assert.Equal(0, origin.Connections);
        }

        [Fact]
        public async Task HttpClientUsesOnlyEndpointBoundBasicOnAnHttpsGateway()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var gateway = new TlsBasicGateway(certificate);
            Assert.True(GatewayEndpoint.TryCreate(gateway.Url, out GatewayEndpoint endpoint));
            var descriptor = new GatewayCredentialDescriptor(
                Guid.NewGuid(),
                "test",
                endpoint.Display,
                GatewayAuthenticationKind.Basic);
            using var credential = new GatewayCredentialSnapshot(
                descriptor,
                "proxy-user",
                "proxy-password".ToCharArray());
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                gateway.Url,
                GatewayAuthenticationKind.Basic,
                descriptor.Id,
                15,
                out UpstreamGatewayConfiguration configuration,
                out _));
            await using var egress = new UpstreamCaptureEgress(
                configuration,
                credential,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()),
                authority.Policy);
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/basic");

            using HttpResponseMessage response = await egress.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None);

            Assert.Equal("authenticated", await response.Content.ReadAsStringAsync());
            LoopbackRequest[] requests = await gateway.WaitForAuthenticationAsync();
            Assert.StartsWith("Basic ", requests[^1].Header("Proxy-Authorization"), StringComparison.Ordinal);
            Assert.All(
                requests,
                item => Assert.True(
                    item.Header("Proxy-Authorization") == null ||
                    item.Header("Proxy-Authorization").StartsWith("Basic ", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task GatewaySelfTarget_IsRefusedBeforeAnyGatewayContact()
        {
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Respond(LoopbackResponse.Ok()));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            using var request = new HttpRequestMessage(HttpMethod.Get, gateway.Url + "/loop");

            Exception exception = await Assert.ThrowsAnyAsync<Exception>(
                () => egress.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None));

            Assert.True(GatewayFailureDiagnostic.TryGet(exception, out GatewayFailureDiagnostic diagnostic));
            Assert.Equal(GatewayEgressFailure.LoopDetected, diagnostic.Failure);
            Assert.Empty(gateway.Requests);
        }

        [Fact]
        public async Task DeadGatewayNeverFallsBackToReachableOrigin()
        {
            await using var origin = new LoopbackHttpServer(_ => LoopbackResponse.Ok("must not be reached"));
            int deadPort = UnusedPort();
            await using var egress = new UpstreamCaptureEgress(
                Configuration($"http://127.0.0.1:{deadPort}"),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            using var request = new HttpRequestMessage(HttpMethod.Get, origin.Origin + "/direct-fallback");

            await Assert.ThrowsAnyAsync<Exception>(() => egress.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None));

            Assert.Empty(origin.Requests);
        }

        [Fact]
        public async Task Gateway407BecomesFixedAuthenticationFailure()
        {
            await using var gateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(new(
                    Status: 407,
                    Reason: "synthetic challenge text",
                    Headers: "Proxy-Authenticate: Basic realm=\"secret-canary\"\r\n")));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/auth");

            Exception failure = await Assert.ThrowsAnyAsync<Exception>(() =>
                egress.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None));

            Assert.True(GatewayFailureDiagnostic.TryGet(failure, out GatewayFailureDiagnostic diagnostic));
            Assert.Equal("gateway.authentication", diagnostic.Code);
            Assert.DoesNotContain("secret-canary", failure.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GatewayDiagnosticsIgnoreUntypedTransportExceptions()
        {
            Assert.False(GatewayFailureDiagnostic.TryGet(new AuthenticationException("origin TLS failure"), out _));
            Assert.False(
                GatewayFailureDiagnostic.TryGet(
                    new HttpRequestException("origin response", null, HttpStatusCode.ProxyAuthenticationRequired),
                    out _));
            Assert.False(
                GatewayFailureDiagnostic.TryGet(
                    new IOException("wrapper", new AuthenticationException("origin TLS failure")),
                    out _));
        }

        [Theory]
        [InlineData("gateway.request", false, "The request failed on the configured gateway route (gateway.request).")]
        [InlineData(
            "gateway.response",
            false,
            "The request failed on the configured gateway route (gateway.response).")]
        [InlineData(
            "gateway.response-timeout",
            false,
            "The request failed on the configured gateway route (gateway.response-timeout).")]
        [InlineData(
            "gateway.websocket-stream",
            true,
            "The WebSocket stream failed on the configured gateway route " + "(gateway.websocket-stream).")]
        public void GatewayRouteDiagnosticsUseConsistentWording(string code, bool stream, string expected)
        {
            Assert.Equal(
                expected,
                stream ? GatewayRouteDiagnostics.StreamFailed(code) : GatewayRouteDiagnostics.RequestFailed(code));
        }

        [Fact]
        public async Task ReturnedHopMarker_IsRefusedWithoutGatewayContact()
        {
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Respond(LoopbackResponse.Ok()));
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            using (HttpResponseMessage seed = await egress.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/seed"),
                HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None))
            {
                Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
            }
            string marker = Assert.Single(gateway.Requests).Header("Via");
            int before = gateway.Requests.Count;
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/");
            request.Headers.TryAddWithoutValidation("Via", marker);

            Exception exception = await Assert.ThrowsAnyAsync<Exception>(
                () => egress.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None));

            Assert.True(GatewayFailureDiagnostic.TryGet(exception, out GatewayFailureDiagnostic diagnostic));
            Assert.Equal(GatewayEgressFailure.LoopDetected, diagnostic.Failure);
            Assert.Equal(before, gateway.Requests.Count);
        }

        [Fact]
        public void HopMarkerRecognitionIsExactAndBounded()
        {
            const string Marker = "xmat-0123456789abcdef0123456789abcdef";

            Assert.True(GatewayHopPolicy.IsLoop($"1.1 {Marker}", Marker));
            Assert.False(GatewayHopPolicy.IsLoop($"1.1 other {Marker}", Marker));
            Assert.False(GatewayHopPolicy.IsLoop($"1.1 {Marker}-other", Marker));
            string fifteen = string.Join(", ", Enumerable.Repeat("1.1 foreign", 15));
            string sixteen = string.Join(", ", Enumerable.Repeat("1.1 foreign", 16));
            string oversized = new('v', 4097);

            Assert.False(GatewayHopPolicy.IsLoop(fifteen, Marker));
            Assert.True(GatewayHopPolicy.IsLoop(sixteen, Marker));
            Assert.True(GatewayHopPolicy.IsLoop(oversized, Marker));
        }

        [Fact]
        public void ReservedLocalPortIsIneligibleWithoutAListeningSocket()
        {
            int reservedPort = UnusedPort();
            var guard = new GatewayLoopGuard(IPAddress.Any, reservedPort == 1 ? 2 : 1);
            guard.AddListener(IPAddress.Any, reservedPort);

            Assert.True(guard.IsLoop(new IPEndPoint(IPAddress.Loopback, reservedPort)));
        }

        [Fact]
        public async Task SixtyFifthActiveGatewayExchangeIsRefusedWithoutWaiting()
        {
            await using var gateway = new HoldingGateway();
            await using var egress = new UpstreamCaptureEgress(
                Configuration(gateway.Url),
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            using var cancellation = new CancellationTokenSource();
            Task<HttpResponseMessage>[] held = Enumerable.Range(0, 64).Select(index => egress.SendAsync(
                    new HttpRequestMessage(HttpMethod.Get, $"http://origin.invalid/held/{index}"),
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token))
                .ToArray();
            await gateway.WaitForConnectionsAsync(64);

            Exception exception = await Assert.ThrowsAnyAsync<Exception>(
                () => egress.SendAsync(
                    new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/refused"),
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token));

            Assert.True(GatewayFailureDiagnostic.TryGet(exception, out GatewayFailureDiagnostic diagnostic));
            Assert.Equal(GatewayEgressFailure.CapacityExceeded, diagnostic.Failure);
            await cancellation.CancelAsync();
            foreach (Task<HttpResponseMessage> task in held)
            {
                try
                {
                    using HttpResponseMessage response = await task;
                }
                catch (Exception cancelled) when (
                    cancelled is OperationCanceledException or HttpRequestException or GatewayEgressException)
                {
                }
            }
        }

        [Fact]
        public async Task OpaqueConnectUsesTheConfiguredSharedHandshakeDeadline()
        {
            await using var gateway = new HoldingGateway();
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                gateway.Url,
                GatewayAuthenticationKind.None,
                null,
                1,
                out UpstreamGatewayConfiguration configuration,
                out _));
            await using var egress = new UpstreamCaptureEgress(
                configuration,
                null,
                new GatewayLoopGuard(IPAddress.Loopback, UnusedPort()));
            Assert.True(OriginAuthority.TryCreate("opaque.example", 443, out OriginAuthority target));
            var elapsed = Stopwatch.StartNew();

            GatewayEgressException failure =
                await Assert.ThrowsAsync<GatewayEgressException>(
                    () => egress.OpenTunnelAsync(target, CancellationToken.None));

            Assert.Equal(GatewayEgressFailure.Deadline, failure.Failure);
            Assert.InRange(elapsed.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
        }

        private static UpstreamGatewayConfiguration Configuration(string endpoint)
        {
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                endpoint,
                GatewayAuthenticationKind.None,
                null,
                15,
                out UpstreamGatewayConfiguration configuration,
                out _));
            return configuration;
        }

        private static int UnusedPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private sealed class GreetingServer : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly byte[] _greeting;
            private readonly Task _serve;

            internal GreetingServer(string greeting)
            {
                _greeting = Encoding.ASCII.GetBytes(greeting);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _serve = Task.Run(ServeAsync);
            }

            internal int Port { get; }
            internal int Connections => Volatile.Read(ref _connections);

            private int _connections;

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                try
                {
                    await _serve;
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                }
                _stop.Dispose();
            }

            private async Task ServeAsync()
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                await client.GetStream().WriteAsync(_greeting, _stop.Token);
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
        }

        private sealed class HoldingGateway : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly List<Task> _connections = new();
            private readonly Task _accept;
            private int _accepted;

            internal HoldingGateway()
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _accept = Task.Run(AcceptAsync);
            }

            internal int Port { get; }
            internal string Url => $"http://127.0.0.1:{Port}";

            internal async Task WaitForConnectionsAsync(int count)
            {
                var timeout = Stopwatch.StartNew();
                while (Volatile.Read(ref _accepted) < count)
                {
                    Assert.True(
                        timeout.Elapsed < TimeSpan.FromSeconds(20),
                        "The gateway did not receive the bounded exchanges.");
                    await Task.Delay(10);
                }
            }

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                try
                {
                    await _accept;
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                }
                Task[] connections;
                lock (_connections)
                {
                    connections = _connections.ToArray();
                }
                await Task.WhenAll(connections);
                _stop.Dispose();
            }

            private async Task AcceptAsync()
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _accepted);
                    Task connection = HoldAsync(client);
                    lock (_connections)
                    {
                        _connections.Add(connection);
                    }
                }
            }

            private async Task HoldAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                    {
                    }
                }
            }
        }

        private sealed class TlsConnectGateway : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly X509Certificate2 _certificate;
            private readonly Task _serve;
            private readonly TaskCompletionSource<LoopbackRequest> _request =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal TlsConnectGateway(X509Certificate2 certificate)
            {
                _certificate = certificate;
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _serve = Task.Run(ServeAsync);
            }

            internal int Port { get; }
            internal string Url => $"https://127.0.0.1:{Port}";
            internal Task<LoopbackRequest> Request => _request.Task;

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                try
                {
                    await _serve;
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or
                        ObjectDisposedException or
                        SocketException or
                        IOException or
                        AuthenticationException)
                {
                }
                _stop.Dispose();
            }

            private async Task ServeAsync()
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        ApplicationProtocols = [SslApplicationProtocol.Http11],
                    },
                    _stop.Token);
                LoopbackRequest request = await LoopbackHttpServer.ReadRequestAsync(tls, _stop.Token);
                _request.TrySetResult(request);
                await tls.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\nok"u8.ToArray(), _stop.Token);
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
        }

        private sealed class TlsBasicGateway : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly X509Certificate2 _certificate;
            private readonly List<Task> _connections = new();
            private readonly List<LoopbackRequest> _requests = new();
            private readonly Task _accept;

            internal TlsBasicGateway(X509Certificate2 certificate)
            {
                _certificate = certificate;
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _accept = Task.Run(AcceptAsync);
            }

            internal int Port { get; }
            internal string Url => $"https://127.0.0.1:{Port}";

            internal async Task<LoopbackRequest[]> WaitForAuthenticationAsync()
            {
                var timeout = Stopwatch.StartNew();
                while (true)
                {
                    lock (_requests)
                    {
                        if (_requests.Any(request =>
                                request.Header("Proxy-Authorization")?.StartsWith(
                                    "Basic ",
                                    StringComparison.Ordinal) == true))
                        {
                            return _requests.ToArray();
                        }
                    }
                    Assert.True(
                        timeout.Elapsed < TimeSpan.FromSeconds(20),
                        "The HTTPS gateway did not receive authentication.");
                    await Task.Delay(10);
                }
            }

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                try
                {
                    await _accept;
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                }
                Task[] connections;
                lock (_connections)
                {
                    connections = _connections.ToArray();
                }
                await Task.WhenAll(connections);
                _stop.Dispose();
            }

            private async Task AcceptAsync()
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Task connection = ServeAsync(client);
                    lock (_connections)
                    {
                        _connections.Add(connection);
                    }
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using (client)
                {
                    await using var tls = new SslStream(client.GetStream());
                    try
                    {
                        await tls.AuthenticateAsServerAsync(
                            new SslServerAuthenticationOptions
                            {
                                ServerCertificate = _certificate,
                                ApplicationProtocols = [SslApplicationProtocol.Http11],
                            },
                            _stop.Token);
                        LoopbackRequest request = await LoopbackHttpServer.ReadRequestAsync(tls, _stop.Token);
                        lock (_requests)
                        {
                            _requests.Add(request);
                        }
                        LoopbackResponse response =
                            request.Header("Proxy-Authorization") == null
                                ? new(
                                    407,
                                    "Proxy Authentication Required",
                                    "Proxy-Authenticate: Basic realm=\"gateway\"\r\n")
                                : LoopbackResponse.Ok("authenticated");
                        await tls.WriteAsync(LoopbackHttpServer.Serialize(response), _stop.Token);
                    }
                    catch (Exception exception) when (
                        !ExceptionUtilities.IsFatal(exception) &&
                        exception is (OperationCanceledException or IOException or AuthenticationException))
                    {
                    }
                }
            }
        }
    }
}
