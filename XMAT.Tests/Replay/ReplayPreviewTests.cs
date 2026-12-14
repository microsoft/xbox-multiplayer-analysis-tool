// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using XMAT.AgentAccess;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;

namespace XMAT.Tests.Replay
{
    // ReplayOperation.PreviewIntent gives a send's refusals in its order, transport as data only; lease and listener
    // steps are left to execution, and nothing makes a sender, reads a capture or touches a certificate.
    public sealed class ReplayPreviewTests
    {
        private const string Thumbprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        // Each case has two or more refusals that apply; the first in execution's order is the one that both report.
        [Theory]
        [InlineData("managed-proxy-connect-to", ReplayOperation.ManagedRouteInvalidCode)]
        [InlineData("managed-windows-auth-https", ReplayOperation.ManagedRouteUnsupportedCode)]
        [InlineData("managed-http2-name", ReplayOperation.ManagedRouteUnsupportedCode)]
        [InlineData("managed-https", ReplayOperation.ManagedRouteScopeCode)]
        [InlineData("proxy-connect-to-certificate", ReplayOperation.ProxyConnectToCode)]
        [InlineData("proxy-certificate-windows", ReplayOperation.ClientCertificateProxyCode)]
        [InlineData("connect-to-windows", ReplayOperation.WindowsAuthConnectToCode)]
        [InlineData("http2-http-denied-connect-to", ReplayOperation.Http2HttpsCode)]
        [InlineData("denied-connect-to-http", ReplayOperation.ConnectToDeniedCode)]
        [InlineData("connect-to-http", ReplayOperation.ConnectToHttpsCode)]
        [InlineData("certificate-windows-http", ReplayOperation.ClientCertificateHttpsCode)]
        [InlineData("windows-http2-authorization", ReplayOperation.WindowsAuthHttp2Code)]
        [InlineData("windows-authorization", ReplayOperation.WindowsAuthAuthorizationCode)]
        [InlineData("invalid-header-before-transport", ReplayOperation.RequestInvalidCode)]
        [InlineData("control-header-before-transport", ReplayOperation.ControlHeaderCode)]
        [InlineData("scoped-before-transport", "replay.destination.scoped-ipv6")]
        [InlineData("plan-before-header", "replay.plan.too-large")]
        [InlineData("unconditional-header-before-template", ReplayOperation.RequestInvalidCode)]
        [InlineData("template-before-header", ReplayOperation.SequenceInvalidCode)]
        [InlineData("options-before-everything", "replay.options.invalid")]
        public async Task EachRefusal_IsTheOneThatPreparingTheRunGives(string scenario, string code)
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:3128", out ReplayProxy proxy));
            Assert.True(ReplayConnectTo.TryParse("127.0.0.1:9", out ReplayConnectTo endpoint));
            Assert.True(ReplayConnectTo.TryParse("0.0.0.0:443", out ReplayConnectTo denied));
            Assert.True(ReplaySequence.TryParse("1-3", out ReplaySequence sequence));
            Assert.True(ReplaySequence.TryParse("1-10000", out ReplaySequence wide));
            const string Invalid = "Bad Name: x";
            (string Url, string Headers, ReplaySequence Sequence, int Repeat, ReplayHttpVersion Version, ReplayConnectTo ConnectTo,
                ReplayProxy Proxy, bool Managed, bool Certificate, bool Windows, bool Unconditional) setup = scenario switch
            {
                "managed-proxy-connect-to" => ("http://127.0.0.1:8081/", "", null, 1, ReplayHttpVersion.Auto, endpoint, proxy, true, false, false, false),
                "managed-windows-auth-https" => ("https://127.0.0.1:8081/", "", null, 1, ReplayHttpVersion.Auto, null, null, true, false, true, false),
                "managed-http2-name" => ("http://localhost:8081/", "", null, 1, ReplayHttpVersion.Http2, null, null, true, false, false, false),
                "managed-https" => ("https://127.0.0.1:8081/", "", null, 1, ReplayHttpVersion.Auto, null, null, true, false, false, false),
                "proxy-connect-to-certificate" => ("https://example.test/", "", null, 1, ReplayHttpVersion.Auto, endpoint, proxy, false, true, false, false),
                "proxy-certificate-windows" => ("https://example.test/", "", null, 1, ReplayHttpVersion.Auto, null, proxy, false, true, true, false),
                "connect-to-windows" => ("https://example.test/", "", null, 1, ReplayHttpVersion.Auto, endpoint, null, false, false, true, false),
                "http2-http-denied-connect-to" => ("http://example.test/", "", null, 1, ReplayHttpVersion.Http2, denied, null, false, false, false, false),
                "denied-connect-to-http" => ("http://example.test/", "", null, 1, ReplayHttpVersion.Auto, denied, null, false, false, false, false),
                "connect-to-http" => ("http://example.test/", "", null, 1, ReplayHttpVersion.Auto, endpoint, null, false, false, false, false),
                "certificate-windows-http" => ("http://example.test/", "", null, 1, ReplayHttpVersion.Auto, null, null, false, true, true, false),
                "windows-http2-authorization" => ("https://example.test/", "Authorization: Basic eA==", null, 1, ReplayHttpVersion.Http2, null, null, false, false, true, false),
                "windows-authorization" => ("https://example.test/", "Authorization: Basic eA==", null, 1, ReplayHttpVersion.Auto, null, null, false, false, true, false),
                "invalid-header-before-transport" => ("https://example.test/", Invalid, null, 1, ReplayHttpVersion.Auto, endpoint, proxy, false, false, false, false),
                "control-header-before-transport" => ("https://example.test/", "Fiddler-Host: elsewhere.test", null, 1, ReplayHttpVersion.Auto, endpoint, proxy, false, false, false, false),
                "scoped-before-transport" => ("http://[fe80::1%12]/", "", null, 1, ReplayHttpVersion.Auto, endpoint, proxy, false, false, false, false),
                "plan-before-header" => ("http://example.test/#", Invalid, wide, 2, ReplayHttpVersion.Auto, null, null, false, false, false, false),
                "unconditional-header-before-template" => ("http://example.test/", Invalid, sequence, 1, ReplayHttpVersion.Auto, null, null, false, false, false, true),
                "template-before-header" => ("http://example.test/", Invalid, sequence, 1, ReplayHttpVersion.Auto, null, null, false, false, false, false),
                "options-before-everything" => ("http://[fe80::1%12]/", Invalid, wide, 0, ReplayHttpVersion.Auto, endpoint, proxy, true, true, true, true),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            var draft = new RequestReplayDraft { Method = "GET", Url = setup.Url, HeadersText = setup.Headers };
            ReplaySource source = setup.Sequence == null ? ReplaySource.FromDraft(draft) : ReplaySource.FromTemplate(draft, setup.Sequence);
            var route = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), Proxy("http://127.0.0.1:8080"), Unopened);
            Assert.True(ReplayClientCertificate.TryParse(Thumbprint, out ReplayClientCertificate certificate));
            using ManagedReplayRouteLease lease = setup.Managed ? route.Acquire() : null;
            var operation = new ReplayOperation();

            OperationResult<ReplayPreviewSummary> preview = operation.PreviewIntent(
                source,
                new ReplayOptions(Repeat: setup.Repeat),
                setup.Unconditional,
                new ReplayPreviewTransportIntent(
                    setup.Version, setup.ConnectTo, setup.Proxy, setup.Managed, setup.Certificate, setup.Windows),
                CancellationToken.None);
            ReplayOperation.PreparedRun prepared = await operation.PrepareRunAsync(
                new ReplayRequest(
                    source,
                    Consenting() with
                    {
                        Repeat = setup.Repeat,
                        Transport = new ReplayTransportOptions(
                            setup.Version, setup.ConnectTo, setup.Proxy, setup.Certificate ? certificate : null, setup.Windows,
                            lease),
                    },
                    setup.Unconditional ? new ReplayEdits(Unconditional: true) : null),
                CancellationToken.None);

            Assert.Equal((OperationOutcome.InvalidInput, code), (preview.Outcome, Assert.Single(preview.Diagnostics).Code));
            Assert.Equal(code, Assert.Single(prepared.Failure.Diagnostics).Code);
            Assert.Equal(setup.Headers, draft.HeadersText);
            route.Invalidate();
        }

        // A preview, which has neither, reports the request instead of claiming either refusal.
        [Fact]
        public async Task TheChecksThatNeedARoutesLease_AreLeftToExecution()
        {
            var route = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), Proxy("http://127.0.0.1:8080"), Unopened);
            var operation = new ReplayOperation();
            var managed = new ReplayPreviewTransportIntent(ManagedRoute: true);
            var looping = ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8080/loop" });
            using (ManagedReplayRouteLease lease = route.Acquire())
            {
                ReplayOperation.PreparedRun loop = await operation.PrepareRunAsync(
                    new ReplayRequest(looping, Consenting() with { Transport = new ReplayTransportOptions(ManagedRoute: lease) }),
                    CancellationToken.None);
                Assert.Equal(ReplayOperation.ManagedRouteLoopCode, Assert.Single(loop.Failure.Diagnostics).Code);
            }

            OperationResult<ReplayPreviewSummary> previewed =
                operation.PreviewIntent(looping, new ReplayOptions(), false, managed, CancellationToken.None);
            Assert.True(previewed.Succeeded);
            Assert.Equal(ReplayPreviewConsents.ManagedProxy, previewed.Value.Consents);

            ManagedReplayRouteLease ended = route.Acquire();
            route.Invalidate();
            ReplayOperation.PreparedRun stale = await operation.PrepareRunAsync(
                new ReplayRequest(
                    ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }),
                    Consenting() with { Transport = new ReplayTransportOptions(ManagedRoute: ended) }),
                CancellationToken.None);
            ended.Dispose();
            Assert.Equal(ReplayOperation.ManagedRouteInvalidCode, Assert.Single(stale.Failure.Diagnostics).Code);
            Assert.True(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }), new ReplayOptions(), false,
                managed, CancellationToken.None).Succeeded);
        }

        // With the real lease (Preview), a stale route plus a proxy gets the combination's refusal and the route alone the
        // ended lease's; both share a code, so their words pin the order. A preview, which has no lease, agrees.
        [Fact]
        public void AManagedRouteWithAProxy_IsRefusedForTheCombinationBeforeItsLease()
        {
            const string Combined =
                "An XMAT-managed proxy route cannot be combined with a separately selected proxy; nothing was sent.";
            const string Ended = "The selected XMAT proxy capture is no longer active; nothing was sent.";
            var route = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), Proxy("http://127.0.0.1:8080"), Unopened);
            var operation = new ReplayOperation();
            var source = ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" });
            var upstream = Proxy("http://127.0.0.1:3128");
            using ManagedReplayRouteLease ended = route.Acquire();
            route.Invalidate();
            Assert.False(ended.IsCurrent);

            var alone = Assert.Single(operation.Preview(
                source, new ReplayOptions(Transport: new ReplayTransportOptions(ManagedRoute: ended))).Diagnostics);
            Assert.Equal((ReplayOperation.ManagedRouteInvalidCode, Ended), (alone.Code, alone.Message));
            var combined = Assert.Single(operation.Preview(
                source, new ReplayOptions(Transport: new ReplayTransportOptions(Proxy: upstream, ManagedRoute: ended))).Diagnostics);
            Assert.Equal((ReplayOperation.ManagedRouteInvalidCode, Combined), (combined.Code, combined.Message));

            var previewed = Assert.Single(operation.PreviewIntent(
                source, new ReplayOptions(), false, new ReplayPreviewTransportIntent(Proxy: upstream, ManagedRoute: true),
                CancellationToken.None).Diagnostics);
            Assert.Equal((ReplayOperation.ManagedRouteInvalidCode, Combined), (previewed.Code, previewed.Message));
        }

        // Every send, repeats included: whether its method can change state, its version (Windows authentication makes
        // Auto HTTP/1.1, as a send does) and its consent categories. The unconditional edit changes a copy only.
        [Fact]
        public void APreviewedRequest_SaysWhatItsSendsWouldNeed()
        {
            var operation = new ReplayOperation();
            Assert.True(ReplaySequence.TryParse("08-10", out ReplaySequence sequence));
            Assert.True(ReplayConnectTo.TryParse("127.0.0.1:9", out ReplayConnectTo endpoint));
            const string Conditional = "If-None-Match: \"v1\"\r\nAccept: */*";
            var template = new RequestReplayDraft { Url = "http://example.test/items/#", HeadersText = Conditional };

            ReplayPreviewSummary numbered = Previewed(operation.PreviewIntent(
                ReplaySource.FromTemplate(template, sequence), new ReplayOptions(Repeat: 2), true,
                new ReplayPreviewTransportIntent(), CancellationToken.None));
            Assert.Equal((6, false, ReplayHttpVersion.Auto, ReplayPreviewConsents.None),
                (numbered.Sends, numbered.UsesUnsafeMethod, numbered.HttpVersion, numbered.Consents));
            Assert.Equal(Conditional, template.HeadersText);

            ReplayPreviewSummary posted = Previewed(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Method = "POST", Url = "https://example.test/" }),
                new ReplayOptions(), false, new ReplayPreviewTransportIntent(ConnectTo: endpoint), CancellationToken.None));
            Assert.Equal((1, true, ReplayPreviewConsents.UnsafeMethod | ReplayPreviewConsents.ConnectTo),
                (posted.Sends, posted.UsesUnsafeMethod, posted.Consents));

            ReplayPreviewSummary authenticated = Previewed(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "https://example.test/" }), new ReplayOptions(), false,
                new ReplayPreviewTransportIntent(ClientCertificate: true, WindowsAuth: true), CancellationToken.None));
            Assert.Equal(
                (ReplayHttpVersion.Http11, ReplayPreviewConsents.ClientCertificate | ReplayPreviewConsents.WindowsAuth),
                (authenticated.HttpVersion, authenticated.Consents));

            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:3128", out ReplayProxy proxy));
            Assert.Equal(ReplayPreviewConsents.Proxy, Previewed(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://example.test/" }), new ReplayOptions(), false,
                new ReplayPreviewTransportIntent(Proxy: proxy), CancellationToken.None)).Consents);
        }

        // For a send's transport and a preview's alike; a transport that it does not change is the same one.
        [Fact]
        public void WindowsAuthentication_AsksForHttp11OnlyInPlaceOfAuto()
        {
            Assert.Same(ReplayTransportOptions.Default, new ReplayOptions().EffectiveTransport);
            var plain = new ReplayTransportOptions(ReplayHttpVersion.Auto);
            Assert.Same(plain, new ReplayOptions(Transport: plain).EffectiveTransport);
            var http2 = new ReplayTransportOptions(ReplayHttpVersion.Http2, WindowsAuth: true);
            Assert.Same(http2, new ReplayOptions(Transport: http2).EffectiveTransport);
            Assert.Equal(
                new ReplayTransportOptions(ReplayHttpVersion.Http11, WindowsAuth: true),
                new ReplayOptions(Transport: new ReplayTransportOptions(WindowsAuth: true)).EffectiveTransport);

            Assert.Equal(ReplayHttpVersion.Http11, new ReplayPreviewTransportIntent(WindowsAuth: true).Effective.HttpVersion);
            Assert.Equal(
                ReplayHttpVersion.Http2,
                new ReplayPreviewTransportIntent(ReplayHttpVersion.Http2, WindowsAuth: true).Effective.HttpVersion);
            Assert.Equal(ReplayHttpVersion.Auto, new ReplayPreviewTransportIntent().Effective.HttpVersion);
        }

        // A send's own checks of its frozen values, in order; a raw preview has no sequence, edit or verification.
        [Theory]
        [InlineData("managed", ReplayOperation.ManagedRouteUnsupportedCode)]
        [InlineData("proxy-before-certificate", RawCodes.Proxy)]
        [InlineData("certificate", RawCodes.ClientCert)]
        [InlineData("windows-auth", RawCodes.WindowsAuth)]
        [InlineData("auto", RawCodes.HttpVersion)]
        [InlineData("http2", RawCodes.HttpVersion)]
        [InlineData("redirects", RawCodes.Redirects)]
        [InlineData("verify", RawCodes.UnsupportedOption)]
        [InlineData("unconditional", RawCodes.UnsupportedOption)]
        [InlineData("connect-to-denied", ReplayOperation.ConnectToDeniedCode)]
        [InlineData("connect-to-http", ReplayOperation.ConnectToHttpsCode)]
        [InlineData("target-denied", RawCodes.TargetDenied)]
        public async Task ARawRequest_IsRefusedAsASendRefusesIt(string scenario, string code)
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:3128", out ReplayProxy proxy));
            Assert.True(ReplayConnectTo.TryParse("127.0.0.1:9", out ReplayConnectTo endpoint));
            Assert.True(ReplayConnectTo.TryParse("0.0.0.0:443", out ReplayConnectTo denied));
            Assert.True(ReplayClientCertificate.TryParse(Thumbprint, out ReplayClientCertificate certificate));
            RawRequestImage http = Image("http://127.0.0.1:9", "GET / HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n");
            RawRequestImage https = Image("https://127.0.0.1:9", "GET / HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n");
            RawRequestImage multicast = Image("http://224.0.0.1:9", "GET / HTTP/1.1\r\nHost: 224.0.0.1:9\r\n\r\n");
            (RawRequestImage Image, ReplayHttpVersion Version, ReplayConnectTo ConnectTo, ReplayProxy Proxy, bool Managed,
                bool Certificate, bool Windows, ReplayOptions Options, bool Unconditional) setup = scenario switch
            {
                "managed" => (http, ReplayHttpVersion.Http11, null, proxy, true, false, false, new ReplayOptions(), false),
                "proxy-before-certificate" => (https, ReplayHttpVersion.Http11, null, proxy, false, true, false, new ReplayOptions(), false),
                "certificate" => (https, ReplayHttpVersion.Http11, null, null, false, true, false, new ReplayOptions(), false),
                "windows-auth" => (https, ReplayHttpVersion.Auto, null, null, false, false, true, new ReplayOptions(), false),
                "auto" => (http, ReplayHttpVersion.Auto, null, null, false, false, false, new ReplayOptions(), false),
                "http2" => (https, ReplayHttpVersion.Http2, null, null, false, false, false, new ReplayOptions(), false),
                "redirects" => (http, ReplayHttpVersion.Http11, null, null, false, false, false, new ReplayOptions(MaxRedirects: 1), false),
                "verify" => (http, ReplayHttpVersion.Http11, null, null, false, false, false, new ReplayOptions(Verify: true), false),
                "unconditional" => (http, ReplayHttpVersion.Http11, null, null, false, false, false, new ReplayOptions(), true),
                "connect-to-denied" => (https, ReplayHttpVersion.Http11, denied, null, false, false, false, new ReplayOptions(), false),
                "connect-to-http" => (http, ReplayHttpVersion.Http11, endpoint, null, false, false, false, new ReplayOptions(), false),
                "target-denied" => (multicast, ReplayHttpVersion.Http11, null, null, false, false, false, new ReplayOptions(), false),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            var route = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), Proxy("http://127.0.0.1:8080"), Unopened);
            using ManagedReplayRouteLease lease = setup.Managed ? route.Acquire() : null;
            ReplaySource source = ReplaySource.FromRaw(setup.Image, CaptureTextSource.Literal);
            var operation = new ReplayOperation();

            OperationResult<ReplayPreviewSummary> preview = operation.PreviewIntent(
                source,
                setup.Options,
                setup.Unconditional,
                new ReplayPreviewTransportIntent(
                    setup.Version, setup.ConnectTo, setup.Proxy, setup.Managed, setup.Certificate, setup.Windows),
                CancellationToken.None);
            ReplayOperation.PreparedRun prepared = await operation.PrepareRunAsync(
                new ReplayRequest(
                    source,
                    setup.Options with
                    {
                        AllowRaw = ReplayRawConsent.For(new ReplayPlanPreview(null, null, 1, false, false, Raw: setup.Image)),
                        AllowConnectTo = true,
                        AllowProxy = true,
                        AllowManagedProxy = true,
                        Transport = new ReplayTransportOptions(
                            setup.Version, setup.ConnectTo, setup.Proxy, setup.Certificate ? certificate : null, setup.Windows,
                            lease),
                    },
                    setup.Unconditional ? new ReplayEdits(Unconditional: true) : null),
                CancellationToken.None);

            Assert.Equal((OperationOutcome.InvalidInput, code), (preview.Outcome, Assert.Single(preview.Diagnostics).Code));
            Assert.Equal(code, Assert.Single(prepared.Failure.Diagnostics).Code);
            route.Invalidate();
        }

        [Fact]
        public void ARawRequestThatEveryCheckLetsThrough_NeedsTheRawConsent()
        {
            Assert.True(ReplayConnectTo.TryParse("127.0.0.1:9", out ReplayConnectTo endpoint));
            RawRequestImage post = Image(
                "https://127.0.0.1:9", "POST /p HTTP/1.1\r\nHost: 127.0.0.1:9\r\nContent-Length: 2\r\n\r\nhi");

            ReplayPreviewSummary summary = Previewed(new ReplayOperation().PreviewIntent(
                ReplaySource.FromRaw(post, CaptureTextSource.Literal), new ReplayOptions(Repeat: 3), false,
                new ReplayPreviewTransportIntent(ReplayHttpVersion.Http11, endpoint), CancellationToken.None));

            Assert.Equal(
                (3, true, ReplayHttpVersion.Http11,
                    ReplayPreviewConsents.Raw | ReplayPreviewConsents.UnsafeMethod | ReplayPreviewConsents.ConnectTo),
                (summary.Sends, summary.UsesUnsafeMethod, summary.HttpVersion, summary.Consents));
        }

        // A supplied request has no captured response: verification is refused only after every other check, VerifyDiff
        // alone contradicts the options, and a raw request refuses it as a send does.
        [Fact]
        public void AskingToVerify_IsRefusedLast()
        {
            var operation = new ReplayOperation();
            var verify = new ReplayOptions(Verify: true);
            var intent = new ReplayPreviewTransportIntent();
            Assert.Equal(ReplayOperation.PreviewBaselineRequiredCode, Refusal(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://example.test/" }), verify, false, intent,
                CancellationToken.None)));
            Assert.Equal(ReplayOperation.RequestInvalidCode, Refusal(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://example.test/", HeadersText = "Bad Name: x" }),
                verify, false, intent, CancellationToken.None)));
            Assert.Equal("replay.options.invalid", Refusal(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://example.test/" }), new ReplayOptions(VerifyDiff: true),
                false, intent, CancellationToken.None)));
            Assert.Equal(RawCodes.UnsupportedOption, Refusal(operation.PreviewIntent(
                ReplaySource.FromRaw(
                    Image("http://127.0.0.1:9", "GET / HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n"), CaptureTextSource.Literal),
                verify, false, new ReplayPreviewTransportIntent(ReplayHttpVersion.Http11), CancellationToken.None)));
        }

        // Whatever the credential flags say: every such seam throws if it is reached.
        [Fact]
        public void APreview_NeverReachesASenderReaderOrCertificate()
        {
            var native = new RecordingCertificateNative();
            native.Throwing.UnionWith(new[] { "open", "find", "list", "metadata", "acquire" });
            var operation = new ReplayOperation
            {
                SenderFactory = () => throw new InvalidOperationException("A preview made a sender."),
                OwnSenderFactory = _ => throw new InvalidOperationException("A preview made a sender of its own."),
                RawSenderFactory = _ => throw new InvalidOperationException("A preview made a raw sender."),
                CaptureReaderFactory = () => throw new InvalidOperationException("A preview read a capture."),
                CertificateNative = native,
            };
            Assert.True(ReplayConnectTo.TryParse("127.0.0.1:9", out ReplayConnectTo endpoint));

            Assert.True(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "https://example.test/", HeadersText = "Accept: */*" }),
                new ReplayOptions(Repeat: 4, Parallelism: 2), true,
                new ReplayPreviewTransportIntent(ClientCertificate: true, WindowsAuth: true), CancellationToken.None).Succeeded);
            Assert.True(operation.PreviewIntent(
                ReplaySource.FromRaw(
                    Image("https://127.0.0.1:9", "GET / HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n"), CaptureTextSource.Literal),
                new ReplayOptions(), false, new ReplayPreviewTransportIntent(ReplayHttpVersion.Http11, endpoint),
                CancellationToken.None).Succeeded);
            Assert.True(operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://127.0.0.1:8081/" }), new ReplayOptions(), false,
                new ReplayPreviewTransportIntent(ManagedRoute: true), CancellationToken.None).Succeeded);
            Assert.Empty(native.Calls);
        }

        // Only composed, sequence or raw requests; transport and consent exist only for a send.
        [Fact]
        public void APreview_TakesNoCaptureFileTransportOrConsent()
        {
            var operation = new ReplayOperation();
            var intent = new ReplayPreviewTransportIntent();
            var draft = ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://example.test/" });
            Assert.Throws<ArgumentException>(() => operation.PreviewIntent(
                ReplaySource.FromFile("capture.saz", ReplaySelection.All), new ReplayOptions(), false, intent, CancellationToken.None));
            Assert.Throws<ArgumentException>(() => operation.PreviewIntent(
                draft, new ReplayOptions(Transport: ReplayTransportOptions.Default), false, intent, CancellationToken.None));
            Assert.Throws<ArgumentException>(() => operation.PreviewIntent(
                draft,
                new ReplayOptions(AllowRaw: ReplayRawConsent.For(new ReplayPlanPreview(
                    null, null, 1, false, false, Raw: Image("http://127.0.0.1:9", "GET / HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n")))),
                false, intent, CancellationToken.None));
            Assert.True(ReplayCredentialOrigin.TryParse("https://example.test", out ReplayCredentialOrigin origin));
            Assert.Throws<ArgumentException>(() => operation.PreviewIntent(
                draft, new ReplayOptions(AllowWindowsAuth: origin), false, intent, CancellationToken.None));
        }

        // Before any check and again before returning, so a cancellation during the non-awaiting checks is never answered.
        [Fact]
        public void ACancelledPreview_ThrowsRatherThanAnswering()
        {
            var operation = new ReplayOperation();
            var intent = new ReplayPreviewTransportIntent();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://example.test/" }), new ReplayOptions(), false,
                intent, cancelled.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => operation.PreviewIntent(
                ReplaySource.FromDraft(new RequestReplayDraft { Url = "http://example.test/", HeadersText = "Bad Name: x" }),
                new ReplayOptions(), false, intent, cancelled.Token));

            // Cancelled while a raw request is checked, once its checks have begun: they pass, and still no summary.
            using var checking = new CancellationTokenSource();
            var digesting = new ReplayOperation { RawDigest = (image, _) => { checking.Cancel(); return image.Sha256; } };
            Assert.ThrowsAny<OperationCanceledException>(() => digesting.PreviewIntent(
                ReplaySource.FromRaw(Image("http://127.0.0.1:9", "GET / HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n"), CaptureTextSource.Literal),
                new ReplayOptions(), false, new ReplayPreviewTransportIntent(ReplayHttpVersion.Http11), checking.Token));
            Assert.True(checking.IsCancellationRequested);
        }

        // On a policy runtime of its own: the caller's cancellation wins over any result, from before the request is read.
        [Theory]
        [InlineData("previewed")]
        [InlineData("invalid")]
        [InlineData("InvalidRequest")]
        [InlineData("LimitExceeded")]
        public async Task ACancelledAgentCall_IsCancelledWhateverItsRequestWouldGive(string outcome)
        {
            JsonElement request = outcome switch
            {
                "previewed" => Composed("GET"),
                "invalid" => Composed("GET", new { name = "Bad Name", value = "x" }),
                "InvalidRequest" => Element("[]"),
                "LimitExceeded" => Composed(new string('A', RequestFileLimits.MaxMethodChars + 1)),
                _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
            };
            await using var adapter = await PolicyAdapter.CreateAsync();
            Assert.Equal(outcome, await adapter.OutcomeAsync(request, CancellationToken.None));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => adapter.Data.PreviewReplayAsync(adapter.Session, request, cancelled.Token));
        }

        // The checks never await, so a cancellation during them wins over their refusal, which is never published.
        [Fact]
        public async Task AnAgentCallCancelledWhileItIsChecked_IsNeverAnswered()
        {
            CancellationTokenSource caller = null;
            var operation = new ReplayOperation { RawDigest = (image, _) => { caller?.Cancel(); return image.Sha256; } };
            await using var adapter = await PolicyAdapter.CreateAsync(operation);

            // A raw request is refused HTTP/2 after its digest: its checks end in a refusal, not a summary.
            var request = JsonSerializer.SerializeToElement(new
            {
                candidate = new
                {
                    raw = new
                    {
                        targetOrigin = "http://127.0.0.1:9",
                        requestBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n")),
                    },
                },
                options = new { httpVersion = "2" },
                route = new { kind = "direct" },
            });
            var refused = await adapter.Data.PreviewReplayAsync(adapter.Session, request, CancellationToken.None);
            Assert.Equal(("invalid", RawCodes.HttpVersion), (refused.GetProperty("state").GetString(), refused.GetProperty("code").GetString()));

            using var cancelling = new CancellationTokenSource();
            caller = cancelling;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => adapter.Data.PreviewReplayAsync(adapter.Session, request, cancelling.Token));
            Assert.True(cancelling.IsCancellationRequested);
        }

        // Counted on its JSON token, escapes decoded, before any text is made: previewed at the bound, LimitExceeded over
        // it even if no text could be made (a lone surrogate, InvalidRequest within the bound); nothing over is made.
        [Fact]
        public async Task AUtf8BodyIsCountedOnItsTokenBeforeItsTextIsMade()
        {
            const int Bound = AgentDataApplication.MaximumPreviewBodyBytes;
            await using var adapter = await PolicyAdapter.CreateAsync();
            var wide = string.Concat(Enumerable.Repeat("\\u96ea", Bound / 3));
            var paired = string.Concat(Enumerable.Repeat("\\u96ea", Bound / 3 - 1)) + "\\ud83d\\ude00";
            Assert.Equal(Bound, await adapter.BodyBytesAsync(Utf8Body(wide + "a")));
            Assert.Equal(Bound, await adapter.BodyBytesAsync(Utf8Body(paired)));
            Assert.Equal(Bound, await adapter.BodyBytesAsync(Utf8Body("\\\"" + new string('b', Bound - 1))));
            Assert.Equal("LimitExceeded", await adapter.OutcomeAsync(Utf8Body(paired + "c"), CancellationToken.None));
            Assert.Equal("LimitExceeded", await adapter.OutcomeAsync(Utf8Body(wide + "\\ud800"), CancellationToken.None));
            Assert.Equal("InvalidRequest", await adapter.OutcomeAsync(Utf8Body("\\ud800"), CancellationToken.None));

            // Refused on this thread before anything awaits: had the text been made, it alone would be over 170 KiB.
            foreach (var over in new[] { Utf8Body(wide + "ab"), Utf8Body(new string('b', Bound + 1)) })
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var refused = adapter.Data.PreviewReplayAsync(adapter.Session, over, CancellationToken.None);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(refused.IsFaulted);
                Assert.Equal(AgentAccessError.LimitExceeded, Assert.IsType<AgentAccessException>(refused.Exception.InnerException).Error);
                Assert.InRange(allocated, 0, 64 * 1024);
            }
        }

        // Consent to everything that a request may need, so that preparing a run stops only at a check.
        private static ReplayOptions Consenting() =>
            new(AllowUnsafeMethods: true, AllowOriginChange: true, AllowConnectTo: true, AllowProxy: true, AllowManagedProxy: true);

        private static ReplayPreviewSummary Previewed(OperationResult<ReplayPreviewSummary> result)
        {
            Assert.True(result.Succeeded, string.Join(", ", result.Diagnostics.Select(diagnostic => diagnostic.Code)));
            return result.Value;
        }

        private static string Refusal(OperationResult<ReplayPreviewSummary> result)
        {
            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            return Assert.Single(result.Diagnostics).Code;
        }

        private static ReplayProxy Proxy(string text)
        {
            Assert.True(ReplayProxy.TryParse(text, out ReplayProxy proxy));
            return proxy;
        }

        private static RawRequestImage Image(string target, string request)
        {
            Assert.True(ReplayRawTarget.TryParse(target, out ReplayRawTarget parsed));
            RawImageResult result = RawRequest.FromBytes(parsed, Encoding.ASCII.GetBytes(request), false, CancellationToken.None);
            Assert.Null(result.Code);
            return result.Image;
        }

        // A composed candidate to a loopback origin, with these headers and an empty UTF-8 body, sent directly.
        private static JsonElement Composed(string method, params object[] headers) => JsonSerializer.SerializeToElement(new
        {
            candidate = new
            {
                parsed = new { method, url = "http://127.0.0.1:9/", headers, body = new { encoding = "utf8", value = "" } },
            },
            route = new { kind = "direct" },
        });

        // A composed POST whose UTF-8 body is this JSON string text, its escapes exactly as written.
        private static JsonElement Utf8Body(string json) => Element(
            "{\"candidate\":{\"parsed\":{\"method\":\"POST\",\"url\":\"http://127.0.0.1:9/\",\"headers\":[]," +
            "\"body\":{\"encoding\":\"utf8\",\"value\":\"" + json + "\"}}},\"route\":{\"kind\":\"direct\"}}");

        private static JsonElement Element(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }

        private static readonly ManagedReplayOpener Unopened =
            (_, _, _) => throw new InvalidOperationException("A preview opened a managed connection.");

        // A policy runtime with one connected session, to call the replay preview adapter directly with a test's operation.
        private sealed class PolicyAdapter : IAsyncDisposable
        {
            private readonly CliTestDirectory _directory;
            private readonly AgentAccessPolicyService _policy;
            private readonly AgentRuntime _runtime;

            private PolicyAdapter(CliTestDirectory directory, AgentAccessPolicyService policy, AgentRuntime runtime, ReplayOperation operation)
            {
                _directory = directory;
                _policy = policy;
                _runtime = runtime;
                Session = runtime.Connect("replay preview");
                Data = new AgentDataApplication(runtime, null, () => true, replayPreview: operation);
            }

            internal AgentSession Session { get; }

            internal AgentDataApplication Data { get; }

            internal static async Task<PolicyAdapter> CreateAsync(ReplayOperation operation = null)
            {
                var directory = new CliTestDirectory();
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                await policy.SaveAsync(new()
                {
                    Enabled = true,
                    Actions = AgentActionAccess.InspectAndExport,
                    DataSharing = AgentDataSharing.Complete,
                }, 0);
                var runtime = new AgentRuntime(policy);
                runtime.Enable();
                return new PolicyAdapter(directory, policy, runtime, operation);
            }

            // The reply's state, or the fixed error that the call gave instead.
            internal async Task<string> OutcomeAsync(JsonElement request, CancellationToken cancellationToken)
            {
                try
                {
                    return (await Data.PreviewReplayAsync(Session, request, cancellationToken)).GetProperty("state").GetString();
                }
                catch (AgentAccessException exception)
                {
                    return exception.Error.ToString();
                }
            }

            internal async Task<long> BodyBytesAsync(JsonElement request)
            {
                var reply = await Data.PreviewReplayAsync(Session, request, CancellationToken.None);
                Assert.Equal("previewed", reply.GetProperty("state").GetString());
                return reply.GetProperty("body").GetProperty("bytes").GetInt64();
            }

            public async ValueTask DisposeAsync()
            {
                await _runtime.DisposeAsync();
                await _policy.DisposeAsync();
                _directory.Dispose();
            }
        }
    }
}
