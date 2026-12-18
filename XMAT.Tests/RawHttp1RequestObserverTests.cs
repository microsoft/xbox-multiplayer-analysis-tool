// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class RawHttp1RequestObserverTests
    {
        private static readonly byte[] PartialObservedHead = "GET /partial HTTP/1.1\r\n"u8.ToArray();

        [Fact]
        public void FragmentedHeadKeepsRawConnectionTokens()
        {
            var heads = new List<RawHttp1RequestHead>();
            var failures = new List<string>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, failures.Add);
            byte[] request = Encoding.ASCII.GetBytes(
                "GET /fragmented HTTP/1.1\r\n" + "Host: example.test\r\n" + "Connection: keep-alive\r\n" +
                "Connection: X-Hop\r\n" +
                "X-Hop: one\r\n\r\n");

            foreach (byte value in request)
            {
                Assert.True(parser.Observe(new[] { value }));
            }

            RawHttp1RequestHead head = Assert.Single(heads);
            Assert.Equal(1, head.Sequence);
            Assert.Equal("GET", head.Method);
            Assert.Equal("/fragmented", head.Target);
            Assert.Contains("X-Hop", head.ConnectionHeaderNames);
            Assert.Empty(failures);
        }

        [Theory]
        [InlineData("HTTP/1.0", "\r\n")]
        [InlineData("HTTP/1.1", "\n")]
        public void Http10AndLfOnlyHeadsAreObserved(string version, string newline)
        {
            var heads = new List<RawHttp1RequestHead>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, _ => { });
            byte[] request = Encoding.ASCII.GetBytes(
                $"GET /version {version}{newline}" + $"Host: example.test{newline}" + $"{newline}");

            Assert.True(parser.Observe(request));

            RawHttp1RequestHead head = Assert.Single(heads);
            Assert.Equal(version, head.Version);
        }

        [Fact]
        public void HeaderLimitWithoutATerminatorFailsClosed()
        {
            var failures = new List<string>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, _ => { }, failures.Add);

            Assert.False(parser.Observe(new byte[ProxyRequestReadPolicy.Default.MaxHeaderBytes]));
            Assert.Single(failures);
        }

        [Fact]
        public void PipelinedHeadsKeepTheirOwnConnectionTokens()
        {
            var heads = new List<RawHttp1RequestHead>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, _ => { });
            byte[] requests = Encoding.ASCII.GetBytes(
                "GET /one HTTP/1.1\r\n" + "Host: example.test\r\n" + "Connection: X-One\r\n" + "X-One: 1\r\n\r\n" +
                "GET /two HTTP/1.1\r\n" +
                "Host: example.test\r\n" +
                "Connection: X-Two\r\n" +
                "X-Two: 2\r\n\r\n");

            Assert.True(parser.Observe(requests));

            Assert.Equal(2, heads.Count);
            Assert.Equal(new long[] { 1, 2 }, heads.Select(head => head.Sequence));
            Assert.Contains("X-One", heads[0].ConnectionHeaderNames);
            Assert.DoesNotContain("X-Two", heads[0].ConnectionHeaderNames);
            Assert.Contains("X-Two", heads[1].ConnectionHeaderNames);
            Assert.DoesNotContain("X-One", heads[1].ConnectionHeaderNames);
        }

        [Fact]
        public void HeaderValueMismatchFailsAssociation()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("value-mismatch", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe("GET /value HTTP/1.1\r\n"u8 + "Host: example.test\r\n"u8 + "X-Value: one\r\n\r\n"u8));
            DefaultHttpContext context = ObservedContext("value-mismatch", "GET", "/value");
            context.Request.Headers["X-Value"] = "two";

            Assert.False(rawRequests.TryConsume(context, out _));
            Assert.Single(logs);
            rawRequests.Unregister("value-mismatch");
        }

        [Theory]
        [InlineData(99, true)]
        [InlineData(100, false)]
        public void HeaderFieldLimitMatchesPolicy(int additionalFields, bool accepted)
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var heads = new List<RawHttp1RequestHead>();
            var failures = new List<string>();
            using var parser = new RawHttp1RequestParser(policy, heads.Add, failures.Add);
            byte[] request = Encoding.ASCII.GetBytes(
                "GET /fields HTTP/1.1\r\n" + "Host: example.test\r\n" +
                string.Concat(Enumerable.Range(0, additionalFields).Select(index => $"X-{index}: v\r\n")) +
                "\r\n");

            Assert.Equal(accepted, parser.Observe(request));
            Assert.Equal(accepted ? 1 : 0, heads.Count);
            Assert.Equal(accepted ? 0 : 1, failures.Count);
        }

        public static IEnumerable<object[]> HeaderNameBytes()
        {
            for (var value = 0; value <= byte.MaxValue; value++)
            {
                yield return
                [
                    value,
                ];
            }
        }

        [Theory]
        [MemberData(nameof(HeaderNameBytes))]
        public void RequestHeadNameByteMatchesKestrelRule(int value)
        {
            var heads = new List<RawHttp1RequestHead>();
            var failures = new List<string>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, failures.Add);

            bool observed = parser.Observe(NameByteRequest(checked((byte)value), trailer: false));

            if (value == ':')
            {
                Assert.True(observed);
                Assert.Contains(Assert.Single(heads).Headers, header => header.Name == "X" && header.Value == "Y: 1");
                Assert.Empty(failures);
            }
            else if (IsKestrelHeaderNameByte(checked((byte)value)))
            {
                Assert.True(observed);
                Assert.Equal(
                    "X" + (char)value + "Y",
                    Assert.Single(heads).Headers.Single(
                            header => !header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        .Name);
                Assert.Empty(failures);
            }
            else
            {
                Assert.False(observed);
                Assert.Single(failures);
            }
        }

        [Theory]
        [MemberData(nameof(HeaderNameBytes))]
        public void TrailerNameByteMatchesKestrelRule(int value)
        {
            var heads = new List<RawHttp1RequestHead>();
            var failures = new List<string>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, failures.Add);

            bool observed = parser.Observe(NameByteRequest(checked((byte)value), trailer: true));

            Assert.Single(heads);
            if (value == ':' || IsKestrelHeaderNameByte(checked((byte)value)))
            {
                Assert.True(observed);
                Assert.Empty(failures);
            }
            else
            {
                Assert.False(observed);
                Assert.Single(failures);
            }
        }

        [Fact]
        public void ChunkedBodyAndTrailersEndBeforeTheNextHead()
        {
            var heads = new List<RawHttp1RequestHead>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, _ => { });
            byte[] requests = Encoding.ASCII.GetBytes(
                "POST /chunked HTTP/1.1\r\n" + "Host: example.test\r\n" + "Transfer-Encoding: chunked\r\n" +
                "Trailer: X-Checksum\r\n\r\n" +
                "4\r\ntest\r\n" +
                "0\r\nX-Checksum: yes\n\n" +
                "GET /after HTTP/1.1\r\n" +
                "Host: example.test\r\n\r\n");

            Assert.True(parser.Observe(requests));

            Assert.Equal(new[] { "/chunked", "/after" }, heads.Select(head => head.Target));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BodySizePolicyDoesNotFailObservation(bool chunked)
        {
            var failures = new List<string>();
            var heads = new List<RawHttp1RequestHead>();
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxBodyBytes = 1,
                MaxChunkCount = 1,
            };
            using var parser = new RawHttp1RequestParser(policy, heads.Add, failures.Add);
            string request = chunked
                ? "POST /body HTTP/1.1\r\n" + "Host: example.test\r\n" + "Transfer-Encoding: chunked\r\n\r\n" +
                    "4\r\ntest\r\n0\r\n\r\n"
                : "POST /body HTTP/1.1\r\n" + "Host: example.test\r\n" + "Content-Length: 4\r\n\r\n" + "test";

            Assert.True(parser.Observe(Encoding.ASCII.GetBytes(request)));

            Assert.Single(heads);
            Assert.Empty(failures);
        }

        [Fact]
        public void ContentLengthBodyEndsBeforeTheNextHead()
        {
            var heads = new List<RawHttp1RequestHead>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, _ => { });
            byte[] requests = Encoding.ASCII.GetBytes(
                "POST /length HTTP/1.1\r\n" + "Host: example.test\r\n" + "Content-Length: 4\r\n\r\n" + "test" +
                "GET /after HTTP/1.1\r\n" +
                "Host: example.test\r\n\r\n");

            Assert.True(parser.Observe(requests));

            Assert.Equal(new[] { "/length", "/after" }, heads.Select(head => head.Target));
        }

        [Fact]
        public void ExpectContinueDoesNotHideTheFollowingRequest()
        {
            var heads = new List<RawHttp1RequestHead>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, _ => { });
            byte[] requests = Encoding.ASCII.GetBytes(
                "POST /continue HTTP/1.1\r\n" + "Host: example.test\r\n" + "Expect: 100-continue\r\n" +
                "Content-Length: 4\r\n\r\n" +
                "test" +
                "GET /after HTTP/1.1\r\n" +
                "Host: example.test\r\n\r\n");

            Assert.True(parser.Observe(requests));

            Assert.Equal(new[] { "/continue", "/after" }, heads.Select(head => head.Target));
        }

        [Fact]
        public void AcceptedUpgradeDoesNotParseHeadLikeFrames()
        {
            var heads = new List<RawHttp1RequestHead>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, _ => { });
            byte[] requestAndFrame = Encoding.ASCII.GetBytes(
                "GET /socket HTTP/1.1\r\n" + "Host: example.test\r\n" + "Connection: Upgrade\r\n" +
                "Upgrade: websocket\r\n\r\n" +
                "GET /frame-lookalike HTTP/1.1\r\n\r\n");

            Assert.True(parser.Observe(requestAndFrame));
            RawHttp1RequestHead head = Assert.Single(heads);

            parser.ResolveUpgrade(head.Sequence, accepted: true);
            Assert.True(parser.Observe("GET /another-frame HTTP/1.1\r\n\r\n"u8));

            Assert.Single(heads);
        }

        [Fact]
        public void UndecidedUpgradeDoesNotParseAheadAndRejectionResumes()
        {
            var heads = new List<RawHttp1RequestHead>();
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, heads.Add, _ => { });
            byte[] requests = Encoding.ASCII.GetBytes(
                "GET /upgrade HTTP/1.1\r\n" + "Host: example.test\r\n" + "Connection: Upgrade\r\n" +
                "Upgrade: h2c\r\n\r\n" +
                "GET /after HTTP/1.1\r\n" +
                "Host: example.test\r\n\r\n");

            Assert.True(parser.Observe(requests));
            RawHttp1RequestHead upgrade = Assert.Single(heads);

            parser.ResolveUpgrade(upgrade.Sequence, accepted: false);

            Assert.Equal(new[] { "/upgrade", "/after" }, heads.Select(head => head.Target));
        }

        [Fact]
        public void DeclinedUpgradeAttributesPendingOverflowToTheNextRequest()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message), budget);
            RawHttp1RequestParser parser = rawRequests.Register("declined-upgrade", policy);
            Assert.True(
                parser.Observe(
                    Encoding.ASCII.GetBytes(
                    "GET /up HTTP/1.1\r\n" + "Host: example.test\r\n" + "Connection: Upgrade\r\n" +
                    "Upgrade: h2c\r\n\r\n")));
            Assert.True(parser.Observe(new byte[20 * 1024]));
            long withPending = budget.ReservedBytes;
            Assert.False(parser.Observe(new byte[30 * 1024]));
            long afterOverflow = budget.ReservedBytes;
            Assert.True(afterOverflow < withPending);
            Assert.True(afterOverflow > 0);
            Assert.True(
                rawRequests.TryConsume(UpgradeContext("declined-upgrade"), out RawHttp1RequestObservation observation));
            Assert.False(observation.Failed);
            long sequence = observation.Head.Sequence;
            observation.Dispose();
            Assert.Equal(sequence + 1, parser.FailureSequence);
            Assert.Equal(0, budget.ReservedBytes);

            Assert.False(rawRequests.TryConsume(ObservedContext("declined-upgrade", "GET", "/next"), out _));
            Assert.Single(diagnostics);
            rawRequests.Unregister("declined-upgrade");
            Assert.Equal(0, budget.ReservedBytes);
        }

        [Fact]
        public void SuccessfulUpgradeMakesPendingOverflowOpaque()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message), budget);
            RawHttp1RequestParser parser = rawRequests.Register("accepted-upgrade", policy);
            Assert.True(
                parser.Observe(
                    Encoding.ASCII.GetBytes(
                    "GET /up HTTP/1.1\r\n" + "Host: example.test\r\n" + "Connection: Upgrade\r\n" +
                    "Upgrade: websocket\r\n\r\n")));
            Assert.True(parser.Observe(new byte[20 * 1024]));
            long withPending = budget.ReservedBytes;
            Assert.False(parser.Observe(new byte[30 * 1024]));
            long afterOverflow = budget.ReservedBytes;
            Assert.True(afterOverflow < withPending);
            Assert.True(afterOverflow > 0);
            Assert.True(
                rawRequests.TryConsume(
                    UpgradeContext("accepted-upgrade", webSocket: true),
                    out RawHttp1RequestObservation observation));
            Assert.False(observation.Failed);
            observation.AcceptUpgrade();
            long acceptedReservation = budget.ReservedBytes;
            Assert.True(acceptedReservation > 0);
            Assert.True(acceptedReservation < afterOverflow);
            Assert.True(parser.Observe(new byte[50 * 1024]));
            Assert.Equal(RawHttp1RequestObservationFailure.None, parser.Failure);
            Assert.Empty(diagnostics);
            observation.Dispose();
            Assert.Equal(0, budget.ReservedBytes);
            rawRequests.Unregister("accepted-upgrade");
            Assert.Equal(0, budget.ReservedBytes);
        }

        [Fact]
        public async Task DivergentObservedHeadAbortsBeforeEgress()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("divergent", ProxyRequestReadPolicy.Default);
            Assert.True(parser.Observe("GET /wire HTTP/1.1\r\nHost: example.test\r\n\r\n"u8));
            var proxy = new WebServiceProxy();
            var egress = new CountingEgress();
            var tunnels = new InterceptedTunnelRegistry();
            tunnels.Register(0, IPAddress.Loopback, 53000, new InterceptedTunnelContext(1000, new ClientRequest()));
            var application = new InterceptedProxyApplication(proxy, egress, tunnels, rawHttp1Requests: rawRequests);
            var context = new DefaultHttpContext();
            context.Connection.Id = "divergent";
            context.Connection.LocalPort = 0;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.RemotePort = 53000;
            context.Request.Protocol = "HTTP/1.1";
            context.Request.Scheme = "https";
            context.Request.Method = "GET";
            context.Request.Path = "/kestrel";
            context.Request.Host = new HostString("example.test");
            context.Features.Get<IHttpRequestFeature>().RawTarget = "/kestrel";
            context.Response.Body = new MemoryStream();

            await application.InvokeAsync(context);

            Assert.Equal(0, egress.Requests);
            Assert.Contains(logs, message => message.Contains("interception.http1", StringComparison.Ordinal));
            rawRequests.Unregister("divergent");
        }

        [Fact]
        public void MissingObservedConnectionIsNotAccepted()
        {
            var logs = new List<string>();
            var connectionIds = new List<int>();
            var rawRequests = new RawHttp1RequestRegistry((connectionId, message) =>
            {
                connectionIds.Add(connectionId);
                logs.Add(message);
            });
            var context = new DefaultHttpContext();
            context.Connection.Id = "missing";
            context.Request.Protocol = "HTTP/1.1";

            Assert.False(rawRequests.TryConsume(context, out _));
            Assert.Single(logs);
            Assert.Equal(0, Assert.Single(connectionIds));
        }

        [Fact]
        public void FailureBeforeConsumptionIsLoggedOnlyWhenRefused()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("early-failure", ProxyRequestReadPolicy.Default);
            Assert.False(
                parser.Observe(
                    Encoding.ASCII.GetBytes(
                        "POST /body HTTP/1.1\r\n" + "Host: example.test\r\n" + "Transfer-Encoding: chunked\r\n\r\n" +
                        "5\nhello\r\n0\r\n\r\n")));
            var context = new DefaultHttpContext();
            context.Connection.Id = "early-failure";
            context.Request.Protocol = "HTTP/1.1";
            context.Request.Method = "POST";
            context.Request.Path = "/body";
            context.Request.Host = new HostString("example.test");
            context.Request.Headers.TransferEncoding = "chunked";
            context.Features.Get<IHttpRequestFeature>().RawTarget = "/body";

            Assert.True(rawRequests.TryConsume(context, out RawHttp1RequestObservation observation));
            Assert.True(observation.Failed);
            Assert.Empty(logs);
            observation.ReportRefusal(0);
            observation.ReportRefusal(0);
            Assert.Single(logs);
            observation.Dispose();
            rawRequests.Unregister("early-failure");
        }

        [Fact]
        public void FailureInNextHeadDoesNotFailTheEarlierObservation()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("next-head", ProxyRequestReadPolicy.Default);
            Assert.False(
                parser.Observe("GET /one HTTP/1.1\r\n"u8 + "Host: example.test\r\n\r\n"u8 + "not-a-request\r\n\r\n"u8));
            DefaultHttpContext first = ObservedContext("next-head", "GET", "/one");

            Assert.True(rawRequests.TryConsume(first, out RawHttp1RequestObservation observation));
            Assert.False(observation.Failed);
            observation.Dispose();
            DefaultHttpContext second = ObservedContext("next-head", "GET", "/two");
            Assert.False(rawRequests.TryConsume(second, out _));
            rawRequests.Unregister("next-head");
            Assert.Single(logs);
        }

        [Fact]
        public void OutOfOrderSequenceFailsTheInvariant()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("out-of-order", ProxyRequestReadPolicy.Default);
            Assert.True(parser.Observe("GET /one HTTP/1.1\r\n"u8 + "Host: example.test\r\n\r\n"u8));
            typeof(RawHttp1RequestParser).GetField("_sequence", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(parser, 2L);
            Assert.True(parser.Observe("GET /two HTTP/1.1\r\n"u8 + "Host: example.test\r\n\r\n"u8));
            DefaultHttpContext first = ObservedContext("out-of-order", "GET", "/one");
            Assert.True(rawRequests.TryConsume(first, out RawHttp1RequestObservation observation));
            observation.Dispose();

            Assert.False(rawRequests.TryConsume(ObservedContext("out-of-order", "GET", "/two"), out _));
            Assert.Single(logs);
            rawRequests.Unregister("out-of-order");
        }

        [Fact]
        public void FailureAfterConsumptionIsLoggedOnlyWhenRefused()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("late-failure", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe(
                    Encoding.ASCII.GetBytes(
                        "POST /body HTTP/1.1\r\n" + "Host: example.test\r\n" + "Transfer-Encoding: chunked\r\n\r\n")));
            var context = new DefaultHttpContext();
            context.Connection.Id = "late-failure";
            context.Request.Protocol = "HTTP/1.1";
            context.Request.Method = "POST";
            context.Request.Path = "/body";
            context.Request.Host = new HostString("example.test");
            context.Request.Headers.TransferEncoding = "chunked";
            context.Features.Get<IHttpRequestFeature>().RawTarget = "/body";
            Assert.True(rawRequests.TryConsume(context, out RawHttp1RequestObservation observation));

            Assert.False(
                parser.Observe(
                    Encoding.ASCII.GetBytes(new string('a', ProxyRequestReadPolicy.Default.MaxChunkLineBytes + 1))));

            Assert.True(observation.Failed);
            Assert.Empty(logs);
            observation.ReportRefusal(0);
            observation.ReportRefusal(0);
            Assert.Single(logs);
            observation.Dispose();
            rawRequests.Unregister("late-failure");
        }

        [Fact]
        public async Task FailureAfterConsumptionRefusesEgress()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("late-egress", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe(
                    Encoding.ASCII.GetBytes(
                        "POST /body HTTP/1.1\r\n" + "Host: example.test\r\n" + "Transfer-Encoding: chunked\r\n\r\n")));
            var proxy = new WebServiceProxy();
            var egress = new CountingEgress();
            var tunnels = new InterceptedTunnelRegistry();
            tunnels.Register(0, IPAddress.Loopback, 53001, new InterceptedTunnelContext(1001, new ClientRequest()));
            var application = new InterceptedProxyApplication(proxy, egress, tunnels, rawHttp1Requests: rawRequests);
            using var body = new GatedBodyStream();
            var context = new DefaultHttpContext();
            context.Connection.Id = "late-egress";
            context.Connection.LocalPort = 0;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.RemotePort = 53001;
            context.Request.Protocol = "HTTP/1.1";
            context.Request.Scheme = "https";
            context.Request.Method = "POST";
            context.Request.Path = "/body";
            context.Request.Host = new HostString("example.test");
            context.Request.Headers.TransferEncoding = "chunked";
            context.Request.Body = body;
            context.Features.Get<IHttpRequestFeature>().RawTarget = "/body";
            context.Response.Body = new MemoryStream();

            Task running = application.InvokeAsync(context);
            await body.Started.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(
                parser.Observe(
                    Encoding.ASCII.GetBytes(new string('a', ProxyRequestReadPolicy.Default.MaxChunkLineBytes + 1))));
            body.Release();
            await WaitForOwnedOperationAsync(running, "late-egress refusal");

            Assert.Equal(0, egress.Requests);
            Assert.Single(logs);
            rawRequests.Unregister("late-egress");
        }

        [Fact]
        public async Task FailureDuringEgressSelectionResetsProvenance()
        {
            var logs = new List<string>();
            var diagnosticConnections = new List<int>();
            var rawRequests = new RawHttp1RequestRegistry((connectionId, message) =>
            {
                diagnosticConnections.Add(connectionId);
                logs.Add(message);
            });
            RawHttp1RequestParser parser = rawRequests.Register("selection-failure", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe(
                    "POST /selection HTTP/1.1\r\n"u8 + "Host: example.test\r\n"u8 +
                    "Transfer-Encoding: chunked\r\n\r\n"u8));
            var proxy = new WebServiceProxy();
            var correctionLogger =
                (Logger)typeof(WebServiceProxy).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(proxy);
            using var correctionLog = new MemoryStream();
            correctionLogger.InitLog(correctionLog, LogLevel.DEBUG);
            ClientRequest selectedRequest = null;
            int failedCorrections = 0;
            proxy.RequestEgressSelected += (_, args) =>
            {
                selectedRequest = args.Request;
                Assert.False(parser.Observe("z\r\n"u8));
            };
            proxy.RequestEgressCorrected += (_, args) =>
            {
                failedCorrections++;
                args.CaptureSucceeded = false;
            };
            var egress = new CountingEgress();
            var failureConnections = new List<int>();
            var tunnels = new InterceptedTunnelRegistry();
            tunnels.Register(0, IPAddress.Loopback, 53003, new InterceptedTunnelContext(1003, new ClientRequest()));
            var application =
                new InterceptedProxyApplication(
                    proxy,
                    egress,
                    tunnels,
                    logObserver: (connectionId, level, _) =>
                    {
                        if (level == LogLevel.ERROR)
                        {
                            failureConnections.Add(connectionId);
                        }
                    },
                    rawHttp1Requests: rawRequests);
            DefaultHttpContext context = ObservedContext("selection-failure", "POST", "/selection");
            context.Connection.LocalPort = 0;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.RemotePort = 53003;
            context.Request.Scheme = "https";
            context.Request.Headers.TransferEncoding = "chunked";
            context.Request.Body = Stream.Null;
            context.Response.Body = new MemoryStream();

            await application.InvokeAsync(context);

            Assert.NotNull(selectedRequest);
            Assert.Equal(EgressProvenance.NotForwarded, selectedRequest.Egress);
            Assert.Equal(0, egress.Requests);
            Assert.Equal(1, failedCorrections);
            Assert.Single(logs);
            Assert.Equal(1003, Assert.Single(diagnosticConnections));
            Assert.Empty(failureConnections);
            correctionLogger.CloseLog();
            string correctionRecorded = Encoding.UTF8.GetString(correctionLog.ToArray());
            Assert.Contains("(1003)", correctionRecorded, StringComparison.Ordinal);
            Assert.Contains("capture.egress-correction", correctionRecorded, StringComparison.Ordinal);
            Assert.Equal(1, correctionRecorded.Split("capture.egress-correction", StringSplitOptions.None).Length - 1);
            rawRequests.Unregister("selection-failure");
        }

        [Fact]
        public void EgressCorrectionOutcomesLogOnlyUnhandledFailure()
        {
            const string Canary = "egress-correction-canary";
            const string Diagnostic =
                "Request egress correction could not be recorded " + "(capture.egress-correction).";
            var proxy = new WebServiceProxy();
            var logger =
                (Logger)typeof(WebServiceProxy).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(proxy);
            using var log = new MemoryStream();
            logger.InitLog(log, LogLevel.DEBUG);
            var notNeeded = new ClientRequest();
            Assert.Equal(
                RequestEgressCorrectionResult.NotNeeded,
                proxy.CorrectRequestEgress(1006, notNeeded, processContext: null));
            int corrections = 0;
            proxy.RequestEgressCorrected += (_, _) =>
            {
                corrections++;
                throw new InvalidOperationException(Canary);
            };
            var failed = new ClientRequest
            {
                Egress = EgressProvenance.Direct,
            };

            Assert.Equal(
                RequestEgressCorrectionResult.Failed,
                proxy.CorrectRequestEgress(1006, failed, processContext: null));
            Assert.Equal(
                RequestEgressCorrectionResult.NotNeeded,
                proxy.CorrectRequestEgress(1006, failed, processContext: null));
            logger.CloseLog();
            string recorded = Encoding.UTF8.GetString(log.ToArray());

            Assert.Equal(EgressProvenance.NotForwarded, failed.Egress);
            Assert.Equal(1, corrections);
            Assert.Equal(1, recorded.Split(Diagnostic, StringSplitOptions.None).Length - 1);
            Assert.Contains("(1006)", recorded, StringComparison.Ordinal);
            Assert.DoesNotContain(Canary, recorded, StringComparison.Ordinal);
        }

        [Fact]
        public async Task FailureDuringBreakpointPauseRefusesEgressSelection()
        {
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { });
            RawHttp1RequestParser parser = rawRequests.Register("pause-failure", ProxyRequestReadPolicy.Default);
            Assert.True(parser.Observe("GET /paused HTTP/1.1\r\n"u8 + "Host: 127.0.0.1:9\r\n\r\n"u8));
            await using var breakpoints = new BreakpointCoordinator("https://127.0.0.1:9/paused");
            var proxy = new WebServiceProxy();
            typeof(WebServiceProxy).GetProperty(
                    nameof(WebServiceProxy.RequestBreakpoints),
                    BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(proxy, breakpoints);
            ClientRequest capturedRequest = null;
            proxy.ReceivedWebRequest += (_, args) => capturedRequest = args.Request;
            bool egressSelected = false;
            proxy.RequestEgressSelected += (_, _) => egressSelected = true;
            var egress = new CountingEgress();
            var tunnels = new InterceptedTunnelRegistry();
            tunnels.Register(0, IPAddress.Loopback, 53004, new InterceptedTunnelContext(1004, new ClientRequest()));
            var application = new InterceptedProxyApplication(proxy, egress, tunnels, rawHttp1Requests: rawRequests);
            DefaultHttpContext context = ObservedContext("pause-failure", "GET", "/paused");
            context.Request.Host = new HostString("127.0.0.1:9");
            context.Connection.LocalPort = 0;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.RemotePort = 53004;
            context.Request.Scheme = "https";
            context.Request.Body = Stream.Null;
            var lifetime = new TrackingRequestLifetimeFeature();
            context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            context.Response.Body = new MemoryStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task running = application.InvokeAsync(context);
            BreakpointPause pause = await breakpoints.ReadNextAsync(timeout.Token);
            parser.ReportUnexpectedFault("pause-failure");
            Assert.Equal(BreakpointDecisionStatus.Accepted, breakpoints.Decide(pause.Id, resume: true));
            await running.WaitAsync(timeout.Token);

            Assert.False(egressSelected);
            Assert.NotNull(capturedRequest);
            Assert.Equal(EgressProvenance.NotForwarded, capturedRequest.Egress);
            Assert.Equal(0, egress.Requests);
            Assert.True(lifetime.Aborted);
            rawRequests.Unregister("pause-failure");
        }

        [Fact]
        public async Task WebSocketFailureAfterConsumptionRefusesOpen()
        {
            var logs = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => logs.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("late-websocket", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe(
                    Encoding.ASCII.GetBytes(
                        "GET /socket HTTP/1.1\r\n" + "Host: example.test\r\n" + "Connection: Upgrade\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Sec-WebSocket-Version: 13\r\n" +
                        "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n")));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proxy = new WebServiceProxy
            {
                WebRequestPolicyAsync = async (_, _) =>
                {
                    entered.TrySetResult();
                    await release.Task;
                    return true;
                },
            };
            var egress = new CountingEgress();
            var tunnels = new InterceptedTunnelRegistry();
            tunnels.Register(0, IPAddress.Loopback, 53002, new InterceptedTunnelContext(1002, new ClientRequest()));
            var application = new InterceptedProxyApplication(proxy, egress, tunnels, rawHttp1Requests: rawRequests);
            var context = new DefaultHttpContext();
            context.Connection.Id = "late-websocket";
            context.Connection.LocalPort = 0;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.RemotePort = 53002;
            context.Request.Protocol = "HTTP/1.1";
            context.Request.Scheme = "https";
            context.Request.Method = "GET";
            context.Request.Path = "/socket";
            context.Request.Host = new HostString("example.test");
            context.Request.Headers.Connection = "Upgrade";
            context.Request.Headers.Upgrade = "websocket";
            context.Request.Headers["Sec-WebSocket-Version"] = "13";
            context.Request.Headers["Sec-WebSocket-Key"] = "dGhlIHNhbXBsZSBub25jZQ==";
            context.Features.Get<IHttpRequestFeature>().RawTarget = "/socket";
            context.Features.Set<IHttpWebSocketFeature>(new TestWebSocketFeature());
            var lifetime = new TrackingRequestLifetimeFeature();
            context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            context.Response.Body = new MemoryStream();

            Task running = application.InvokeAsync(context);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                parser.ReportUnexpectedFault("synthetic-late-failure");
            }
            finally
            {
                release.TrySetResult();
            }
            await WaitForOwnedOperationAsync(running, "late-websocket refusal");

            Assert.Equal(0, egress.WebSocketRequests);
            Assert.True(lifetime.Aborted);
            Assert.Single(logs);
            rawRequests.Unregister("late-websocket");
        }

        [Fact]
        public async Task WebSocketFailureAfterSelectionRaisesOneEgressCorrection()
        {
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { });
            RawHttp1RequestParser parser = rawRequests.Register("websocket-correction", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe(
                    "GET /socket HTTP/1.1\r\n"u8 + "Host: example.test\r\n"u8 + "Connection: Upgrade\r\n"u8 +
                    "Upgrade: websocket\r\n"u8 +
                    "Sec-WebSocket-Version: 13\r\n"u8 +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"u8));
            var proxy = new WebServiceProxy();
            ClientRequest selectedRequest = null;
            proxy.RequestEgressSelected += (_, args) =>
            {
                selectedRequest = args.Request;
                parser.ReportUnexpectedFault("synthetic-websocket-failure");
            };
            int corrections = 0;
            proxy.RequestEgressCorrected += (_, _) => corrections++;
            var egress = new CountingEgress();
            var tunnels = new InterceptedTunnelRegistry();
            tunnels.Register(0, IPAddress.Loopback, 53005, new InterceptedTunnelContext(1005, new ClientRequest()));
            var application = new InterceptedProxyApplication(proxy, egress, tunnels, rawHttp1Requests: rawRequests);
            DefaultHttpContext context = ObservedContext("websocket-correction", "GET", "/socket");
            context.Connection.LocalPort = 0;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.RemotePort = 53005;
            context.Request.Scheme = "https";
            context.Request.Headers.Connection = "Upgrade";
            context.Request.Headers.Upgrade = "websocket";
            context.Request.Headers["Sec-WebSocket-Version"] = "13";
            context.Request.Headers["Sec-WebSocket-Key"] = "dGhlIHNhbXBsZSBub25jZQ==";
            context.Features.Set<IHttpWebSocketFeature>(new TestWebSocketFeature());
            var lifetime = new TrackingRequestLifetimeFeature();
            context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            context.Response.Body = new MemoryStream();

            await application.InvokeAsync(context);

            Assert.NotNull(selectedRequest);
            Assert.Equal(EgressProvenance.NotForwarded, selectedRequest.Egress);
            Assert.Equal(1, corrections);
            Assert.Equal(0, egress.WebSocketRequests);
            Assert.True(lifetime.Aborted);
            rawRequests.Unregister("websocket-correction");
        }

        [Fact]
        public async Task FailedObservationBeforeWebSocketSelectionSkipsSelectionAndOpen()
        {
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { });
            RawHttp1RequestParser parser =
                rawRequests.Register("websocket-preselection", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe(
                    "GET /socket HTTP/1.1\r\n"u8 + "Host: example.test\r\n"u8 + "Connection: Upgrade\r\n"u8 +
                    "Upgrade: websocket\r\n"u8 +
                    "Sec-WebSocket-Version: 13\r\n"u8 +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"u8));
            DefaultHttpContext context = UpgradeContext("websocket-preselection", webSocket: true, target: "/socket");
            context.Request.Headers["Sec-WebSocket-Version"] = "13";
            context.Request.Headers["Sec-WebSocket-Key"] = "dGhlIHNhbXBsZSBub25jZQ==";
            Assert.True(rawRequests.TryConsume(context, out RawHttp1RequestObservation observation));
            parser.ReportUnexpectedFault("synthetic-preselection-failure");
            var proxy = new WebServiceProxy();
            bool selected = false;
            proxy.RequestEgressSelected += (_, _) => selected = true;
            var egress = new CountingEgress();
            var application =
                new InterceptedProxyApplication(
                    proxy,
                    egress,
                    new InterceptedTunnelRegistry(),
                    rawHttp1Requests: rawRequests);
            context.Request.Scheme = "https";
            context.Features.Set<IHttpWebSocketFeature>(new TestWebSocketFeature());
            var lifetime = new TrackingRequestLifetimeFeature();
            context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            context.Response.Body = new MemoryStream();
            var clientRequest = new ClientRequest
            {
                Egress = EgressProvenance.NotForwarded,
            };
            var tunnel = new InterceptedTunnelContext(1007, new ClientRequest());

            Assert.False(
                await application.TrySelectWebSocketEgressAsync(
                    context,
                    tunnel,
                    clientRequest,
                    observation,
                    CancellationToken.None));

            Assert.False(selected);
            Assert.Equal(0, egress.WebSocketRequests);
            Assert.True(lifetime.Aborted);
            observation.Dispose();
            rawRequests.Unregister("websocket-preselection");
        }

        [Theory]
        [InlineData("normal")]
        [InlineData("failed")]
        [InlineData("overflow")]
        public void ObserverBudgetReturnsToItsStartingValue(string scenario)
        {
            ProxyRequestReadPolicy policy =
                scenario == "overflow"
                    ? ProxyRequestReadPolicy.Default with
                    {
                        MaxAggregateBufferedBytes = 128,
                    }
                    : ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long starting = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            RawHttp1RequestParser parser = rawRequests.Register("budget", policy);

            if (scenario == "normal")
            {
                Assert.True(parser.Observe("GET /budget HTTP/1.1\r\n"u8 + "Host: example.test\r\n\r\n"u8));
                Assert.True(
                    rawRequests.TryConsume(
                        ObservedContext("budget", "GET", "/budget"),
                        out RawHttp1RequestObservation observation));
                Assert.True(budget.ReservedBytes > starting);
                observation.Dispose();
            }
            else
            {
                Assert.False(
                    parser.Observe(scenario == "failed" ? "not-a-request\r\n\r\n"u8 : "GET /overflow HTTP/1.1\r\n"u8));
            }
            rawRequests.Unregister("budget");

            Assert.Equal(starting, budget.ReservedBytes);
        }

        [Fact]
        public async Task PumpUnexpectedSourceFailureLogsSanitizedDiagnosticPropagatesAndCleansUp()
        {
            const string Canary = "Synthetic source failure";
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message), budget);
            RawHttp1RequestParser parser = rawRequests.Register("unexpected-pump", policy);
            Assert.True(parser.Observe("GET /partial HTTP/1.1\r\n"u8));
            Assert.True(budget.ReservedBytes > startingReservation);
            using var sourceStream = new ThrowingReadStream(new InvalidOperationException(Canary));
            PipeReader source = PipeReader.Create(sourceStream);
            var destination = new Pipe();

            await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    WaitForOwnedOperationAsync(
                        RawHttp1ConnectionMiddleware.PumpAsync(
                            source,
                            destination.Writer,
                            parser,
                            CancellationToken.None),
                        "unexpected source pump"));
            Assert.Equal(
                "The intercepted HTTP/1.x observer failed " + "(interception.http1.observer).",
                Assert.Single(diagnostics));
            Assert.DoesNotContain(Canary, diagnostics[0], StringComparison.Ordinal);
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await destination.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            rawRequests.Unregister("unexpected-pump");
            Assert.Equal(startingReservation, budget.ReservedBytes);
            await destination.Reader.CompleteAsync();
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpDestinationFailureLogsSanitizedDiagnosticAndPropagates()
        {
            const string Canary = "Synthetic destination failure";
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("destination-failure", ProxyRequestReadPolicy.Default);
            Assert.True(
                parser.Observe(
                    "GET /up HTTP/1.1\r\n"u8 + "Host: example.test\r\n"u8 + "Connection: Upgrade\r\n"u8 +
                    "Upgrade: websocket\r\n\r\n"u8));
            Assert.True(
                rawRequests.TryConsume(
                    UpgradeContext("destination-failure", webSocket: true),
                    out RawHttp1RequestObservation observation));
            observation.AcceptUpgrade();
            observation.Dispose();
            var source = new Pipe();
            await source.Writer.WriteAsync("opaque"u8.ToArray());
            await source.Writer.CompleteAsync();
            var destination = new ThrowingPipeWriter(new IOException(Canary));

            IOException propagated =
                await Assert.ThrowsAsync<IOException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(
                                source.Reader,
                                destination,
                                parser,
                                CancellationToken.None),
                            "destination failure pump"));

            Assert.Equal(Canary, propagated.Message);
            Assert.Equal(
                "The intercepted HTTP/1.x observer failed " + "(interception.http1.observer).",
                Assert.Single(diagnostics));
            Assert.Same(propagated, destination.CompletionFailure);
            Assert.Equal(RawHttp1RequestObservationFailure.None, parser.Failure);
            rawRequests.Unregister("destination-failure");
            await source.Reader.CompleteAsync();
        }

        [Fact]
        public async Task PumpDiagnosticFailureIsAccumulatedAndDestinationCompletes()
        {
            var diagnosticFailure = new OutOfMemoryException("Synthetic diagnostic failure");
            using var parser =
                new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, _ => { }, _ => throw diagnosticFailure);
            var sourceFailure = new InvalidOperationException("Synthetic pump failure");
            using var sourceStream = new ThrowingReadStream(sourceFailure);
            PipeReader source = PipeReader.Create(sourceStream);
            var destination = new Pipe();

            OutOfMemoryException propagated =
                await Assert.ThrowsAsync<OutOfMemoryException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(
                                source,
                                destination.Writer,
                                parser,
                                CancellationToken.None),
                            "diagnostic failure pump"));
            Assert.Same(diagnosticFailure, propagated);
            OutOfMemoryException completed =
                await Assert.ThrowsAsync<OutOfMemoryException>(
                    async () => await destination.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(diagnosticFailure, completed);
            await destination.Reader.CompleteAsync();
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpCompletionFailureReportsFaultAndUnblocksDestination()
        {
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("completion-failure", ProxyRequestReadPolicy.Default);
            var source = new Pipe();
            await source.Writer.CompleteAsync();
            var completionFailure = new IOException("Synthetic completion failure");
            var destination = new ThrowingPipeWriter(flushFailure: null, completionFailure: completionFailure);

            IOException propagated =
                await Assert.ThrowsAsync<IOException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(
                                source.Reader,
                                destination,
                                parser,
                                CancellationToken.None),
                            "completion failure pump"));

            Assert.Same(completionFailure, propagated);
            Assert.Equal(
                "The intercepted HTTP/1.x observer failed " + "(interception.http1.observer).",
                Assert.Single(diagnostics));
            await destination.Completed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(completionFailure, destination.CompletionFailure);
            rawRequests.Unregister("completion-failure");
            await source.Reader.CompleteAsync();
        }

        [Fact]
        public async Task PumpCompletionDiagnosticFailureIsAccumulated()
        {
            var diagnosticFailure = new OutOfMemoryException("Synthetic completion diagnostic failure");
            using var parser =
                new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, _ => { }, _ => throw diagnosticFailure);
            var source = new Pipe();
            await source.Writer.CompleteAsync();
            var completionFailure = new InvalidOperationException("Synthetic completion failure");
            var destination = new ThrowingPipeWriter(flushFailure: null, completionFailure: completionFailure);

            OutOfMemoryException propagated =
                await Assert.ThrowsAsync<OutOfMemoryException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(
                                source.Reader,
                                destination,
                                parser,
                                CancellationToken.None),
                            "completion diagnostic failure pump"));

            Assert.Same(diagnosticFailure, propagated);
            await destination.Completed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(diagnosticFailure, destination.CompletionFailure);
            await source.Reader.CompleteAsync();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PumpCompletionFailureReplacesExpectedTermination(bool cancellation)
        {
            Exception expected =
                cancellation
                    ? new OperationCanceledException("Synthetic stop cancellation")
                    : new IOException("Synthetic source teardown");
            using var sourceStream = new ThrowingReadStream(expected);
            PipeReader source = PipeReader.Create(sourceStream);
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { });
            RawHttp1RequestParser parser =
                rawRequests.Register("completion-replacement", ProxyRequestReadPolicy.Default);
            var replacement = new InvalidOperationException("Synthetic completion replacement");
            var destination = new ThrowingPipeWriter(flushFailure: null, completionFailure: replacement);
            using var stopping = new CancellationTokenSource();
            if (cancellation)
            {
                stopping.Cancel();
            }

            InvalidOperationException propagated =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(source, destination, parser, stopping.Token),
                            "completion replacement pump"));

            Assert.Same(replacement, propagated);
            Assert.Equal(1, destination.CompleteAsyncAttempts);
            Assert.Equal(1, destination.CompleteAttempts);
            await destination.Completed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(replacement, destination.CompletionFailure);
            rawRequests.Unregister("completion-replacement");
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpFatalBearingCancellationOutranksCompletionFailure()
        {
            using var stopping = new CancellationTokenSource();
            var inner = new OutOfMemoryException("Synthetic fatal cancellation cause");
            var fatalCancellation =
                new OperationCanceledException("Synthetic fatal-bearing cancellation", inner, stopping.Token);
            using var sourceStream = new CancellationTriggeredThrowingReadStream(fatalCancellation);
            PipeReader source = PipeReader.Create(sourceStream);
            using var parser = new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, _ => { }, _ => { });
            var completionFailure = new InvalidOperationException("Synthetic completion failure");
            var destination = new ThrowingPipeWriter(flushFailure: null, completionFailure: completionFailure);

            Task running = RawHttp1ConnectionMiddleware.PumpAsync(source, destination, parser, stopping.Token);
            await sourceStream.Started.WaitAsync(TimeSpan.FromSeconds(5));
            stopping.Cancel();
            OperationCanceledException propagated =
                await Assert.ThrowsAsync<OperationCanceledException>(
                    () => WaitForOwnedOperationAsync(running, "fatal-bearing cancellation pump"));

            Assert.Same(propagated, destination.CompletionFailure);
            var chain = new List<Exception>();
            for (Exception current = propagated; current != null; current = current.InnerException)
            {
                chain.Add(current);
            }
            Assert.Contains(chain, exception => ReferenceEquals(exception, fatalCancellation));
            Assert.Contains(chain, exception => ReferenceEquals(exception, inner));
            Assert.NotSame(completionFailure, propagated);
            Assert.Equal(1, destination.CompleteAsyncAttempts);
            Assert.Equal(1, destination.CompleteAttempts);
            await destination.Completed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(propagated, destination.CompletionFailure);
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpFallbackCompletionFailureReplacesSourceTeardown()
        {
            var teardown = new IOException("Synthetic source teardown");
            using var sourceStream = new ThrowingReadStream(teardown);
            PipeReader source = PipeReader.Create(sourceStream);
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { });
            RawHttp1RequestParser parser = rawRequests.Register("fallback-replacement", ProxyRequestReadPolicy.Default);
            var replacement = new InvalidOperationException("Synthetic fallback replacement");
            var destination =
                new ThrowingPipeWriter(flushFailure: null, completionFailure: teardown, fallbackFailure: replacement);

            InvalidOperationException propagated =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(source, destination, parser, CancellationToken.None),
                            "fallback replacement pump"));

            Assert.Same(replacement, propagated);
            Assert.Equal(1, destination.CompleteAsyncAttempts);
            Assert.Equal(1, destination.CompleteAttempts);
            rawRequests.Unregister("fallback-replacement");
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpFallbackDiagnosticFailureIsAccumulated()
        {
            var teardown = new IOException("Synthetic source teardown");
            using var sourceStream = new ThrowingReadStream(teardown);
            PipeReader source = PipeReader.Create(sourceStream);
            var diagnosticFailure = new OutOfMemoryException("Synthetic fallback diagnostic failure");
            using var parser =
                new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, _ => { }, _ => throw diagnosticFailure);
            var fallbackFailure = new InvalidOperationException("Synthetic fallback failure");
            var destination =
                new ThrowingPipeWriter(
                    flushFailure: null,
                    completionFailure: teardown,
                    fallbackFailure: fallbackFailure);

            OutOfMemoryException propagated =
                await Assert.ThrowsAsync<OutOfMemoryException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(source, destination, parser, CancellationToken.None),
                            "fallback diagnostic failure pump"));

            Assert.Same(diagnosticFailure, propagated);
            Assert.Equal(1, destination.CompleteAsyncAttempts);
            Assert.Equal(1, destination.CompleteAttempts);
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpFallbackNonFatalDiagnosticPreservesEarlierFailure()
        {
            var teardown = new IOException("Synthetic source teardown");
            using var sourceStream = new ThrowingReadStream(teardown);
            PipeReader source = PipeReader.Create(sourceStream);
            var diagnosticFailure = new ArgumentException("Synthetic diagnostic failure");
            using var parser =
                new RawHttp1RequestParser(ProxyRequestReadPolicy.Default, _ => { }, _ => throw diagnosticFailure);
            var fallbackFailure = new InvalidOperationException("Synthetic fallback failure");
            var destination =
                new ThrowingPipeWriter(
                    flushFailure: null,
                    completionFailure: teardown,
                    fallbackFailure: fallbackFailure);

            InvalidOperationException propagated =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(source, destination, parser, CancellationToken.None),
                            "fallback nonfatal diagnostic pump"));

            Assert.Same(fallbackFailure, propagated);
            Assert.NotSame(diagnosticFailure, propagated);
            Assert.Equal(1, destination.CompleteAsyncAttempts);
            Assert.Equal(1, destination.CompleteAttempts);
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpFatalCompletionFailureOutranksExistingNonFatalFailure()
        {
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("fatal-completion", ProxyRequestReadPolicy.Default);
            var source = new Pipe();
            await source.Writer.WriteAsync(("GET /ok HTTP/1.1\r\n"u8 + "Host: example.test\r\n\r\n"u8).ToArray());
            await source.Writer.CompleteAsync();
            var existing = new InvalidOperationException("Synthetic flush failure");
            var fatal = new OutOfMemoryException("Synthetic fatal completion failure");
            var destination = new ThrowingPipeWriter(existing, fatal);

            OutOfMemoryException propagated =
                await Assert.ThrowsAsync<OutOfMemoryException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(
                                source.Reader,
                                destination,
                                parser,
                                CancellationToken.None),
                            "fatal completion pump"));

            Assert.Same(fatal, propagated);
            Assert.Single(diagnostics);
            await destination.Completed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(fatal, destination.CompletionFailure);
            rawRequests.Unregister("fatal-completion");
            await source.Reader.CompleteAsync();
        }

        [Fact]
        public async Task PumpExistingFatalFailureOutranksNonFatalCompletionFailure()
        {
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("existing-fatal", ProxyRequestReadPolicy.Default);
            var fatal = new OutOfMemoryException("Synthetic source fatal failure");
            using var sourceStream = new ThrowingReadStream(fatal);
            PipeReader source = PipeReader.Create(sourceStream);
            var completionFailure = new InvalidOperationException("Synthetic completion failure");
            var destination = new ThrowingPipeWriter(flushFailure: null, completionFailure: completionFailure);

            OutOfMemoryException propagated =
                await Assert.ThrowsAsync<OutOfMemoryException>(
                    () =>
                        WaitForOwnedOperationAsync(
                            RawHttp1ConnectionMiddleware.PumpAsync(source, destination, parser, CancellationToken.None),
                            "existing fatal pump"));

            Assert.Same(fatal, propagated);
            Assert.Single(diagnostics);
            await destination.Completed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(fatal, destination.CompletionFailure);
            rawRequests.Unregister("existing-fatal");
            await source.CompleteAsync();
        }

        [Fact]
        public async Task PumpFatalSourceFailurePropagatesCompletesPipeAndReleasesBudget()
        {
            var diagnostics = new List<string>();
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message), budget);
            RawHttp1RequestParser parser = rawRequests.Register("fatal-pump", policy);
            Assert.True(parser.Observe("GET /partial HTTP/1.1\r\n"u8));
            Assert.True(budget.ReservedBytes > startingReservation);
            var fatal = new OutOfMemoryException("Synthetic fatal failure");
            using var sourceStream = new ThrowingReadStream(fatal);
            PipeReader source = PipeReader.Create(sourceStream);
            var destination = new Pipe();
            Task running =
                RawHttp1ConnectionMiddleware.PumpAsync(source, destination.Writer, parser, CancellationToken.None);
            try
            {
                OutOfMemoryException propagated =
                    await Assert.ThrowsAsync<OutOfMemoryException>(
                        () => WaitForOwnedOperationAsync(running, "fatal source pump"));
                Assert.Same(fatal, propagated);
                Assert.Empty(diagnostics);
                OutOfMemoryException completed =
                    await Assert.ThrowsAsync<OutOfMemoryException>(
                        async () => await destination.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Same(fatal, completed);
            }
            finally
            {
                source.CancelPendingRead();
                destination.Reader.CancelPendingRead();
                rawRequests.Unregister("fatal-pump");
                try
                {
                    await WaitForOwnedOperationAsync(running, "fatal source pump cleanup");
                }
                catch (TimeoutException exception)
                {
                    throw new TimeoutException("Fatal source pump did not stop after cancellation.", exception);
                }
                catch (Exception)
                {
                }
                try
                {
                    await destination.Reader.CompleteAsync();
                }
                catch (Exception)
                {
                }
                try
                {
                    await source.CompleteAsync();
                }
                catch (Exception)
                {
                }
            }
            Assert.Equal(startingReservation, budget.ReservedBytes);
        }

        [Fact]
        public async Task MiddlewareFatalPumpFailureRestoresTransportAndUnregisters()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            var fatal = new OutOfMemoryException("Synthetic middleware fatal failure");
            using var sourceStream = new ThrowingReadStream(fatal);
            PipeReader input = PipeReader.Create(sourceStream);
            var output = new Pipe();
            var original = new TestDuplexPipe(input, output.Writer);
            var context = new DefaultConnectionContext("fatal-middleware")
            {
                Transport = original,
            };

            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async connection =>
                    {
                        _ = await connection.Transport.Input.ReadAsync();
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                OutOfMemoryException propagated =
                    await Assert.ThrowsAsync<OutOfMemoryException>(
                        () => WaitForOwnedOperationAsync(running, "fatal middleware"));

                Assert.Same(fatal, propagated);
                Assert.Same(original, context.Transport);
                Assert.Equal(0, budget.ReservedBytes);
                RawHttp1RequestParser replacement = rawRequests.Register("fatal-middleware", policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister("fatal-middleware");
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }

        [Fact]
        public async Task MiddlewareClassifiedTeardownIsSuppressedAfterCleanup()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            var teardown = new IOException("Synthetic TLS truncation");
            using var sourceStream = new GatedThrowingReadStream(teardown, PartialObservedHead.ToArray());
            PipeReader input = PipeReader.Create(sourceStream);
            var output = new Pipe();
            var original = new TestDuplexPipe(input, output.Writer);
            var context = new DefaultConnectionContext("teardown-middleware")
            {
                Transport = original,
            };
            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async connection =>
                    {
                        await DrainObservedPrefixAsync(connection, budget, startingReservation);
                        await sourceStream.Started;
                        sourceStream.Release();
                        try
                        {
                            _ = await connection.Transport.Input.ReadAsync();
                        }
                        catch (IOException exception)
                        {
                            Assert.Same(teardown, exception);
                            ExceptionDispatchInfo.Throw(exception);
                        }
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                await WaitForOwnedOperationAsync(running, "classified source teardown");
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register("teardown-middleware", policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister("teardown-middleware");
                Assert.Equal(startingReservation, budget.ReservedBytes);
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }

        [Fact]
        public async Task MiddlewareUnexpectedPumpFailureIsRethrownAfterCleanup()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { });
            var unexpected = new InvalidOperationException("Synthetic unexpected pump failure");
            using var sourceStream = new ThrowingReadStream(unexpected);
            PipeReader input = PipeReader.Create(sourceStream);
            var output = new Pipe();
            var original = new TestDuplexPipe(input, output.Writer);
            var context = new DefaultConnectionContext("unexpected-middleware")
            {
                Transport = original,
            };
            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async connection =>
                    {
                        _ = await connection.Transport.Input.ReadAsync();
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                InvalidOperationException propagated =
                    await Assert.ThrowsAsync<InvalidOperationException>(
                        () => WaitForOwnedOperationAsync(running, "unexpected-fault middleware"));
                Assert.Same(unexpected, propagated);
                Assert.Same(original, context.Transport);
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }

        [Fact]
        public async Task MiddlewareDiagnosticFailureIsPublishedAndCleanupCompletes()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var diagnosticFailure = new OutOfMemoryException("Synthetic middleware diagnostic failure");
            var rawRequests = new RawHttp1RequestRegistry((_, _) => ExceptionDispatchInfo.Throw(diagnosticFailure));
            using var sourceStream = new ThrowingReadStream(new InvalidOperationException("Synthetic pump failure"));
            PipeReader input = PipeReader.Create(sourceStream);
            var output = new Pipe();
            var original = new TestDuplexPipe(input, output.Writer);
            var context = new DefaultConnectionContext("diagnostic-middleware")
            {
                Transport = original,
            };
            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async connection =>
                    {
                        _ = await connection.Transport.Input.ReadAsync();
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                OutOfMemoryException propagated =
                    await Assert.ThrowsAsync<OutOfMemoryException>(
                        () => WaitForOwnedOperationAsync(running, "middleware diagnostic failure"));
                Assert.Same(diagnosticFailure, propagated);
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register("diagnostic-middleware", policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister("diagnostic-middleware");
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }

        [Fact]
        public async Task MiddlewarePumpFailureIsRethrownWhenNextSwallowsReadFailure()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { });
            var unexpected = new InvalidOperationException("Synthetic isolated pump failure");
            using var sourceStream = new ThrowingReadStream(unexpected);
            PipeReader input = PipeReader.Create(sourceStream);
            var output = new Pipe();
            var original = new TestDuplexPipe(input, output.Writer);
            var context = new DefaultConnectionContext("isolated-pump-failure")
            {
                Transport = original,
            };
            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async connection =>
                    {
                        try
                        {
                            _ = await connection.Transport.Input.ReadAsync();
                        }
                        catch (InvalidOperationException)
                        {
                        }
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                InvalidOperationException propagated =
                    await Assert.ThrowsAsync<InvalidOperationException>(
                        () => WaitForOwnedOperationAsync(running, "isolated pump failure"));
                Assert.Same(unexpected, propagated);
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register("isolated-pump-failure", policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister("isolated-pump-failure");
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }

        [Theory]
        [InlineData("fresh")]
        [InlineData("unrelated-oce")]
        [InlineData("wrapper")]
        [InlineData("aggregate-related")]
        [InlineData("empty-aggregate")]
        [InlineData("mixed-aggregate")]
        public async Task MiddlewareSourceTeardownSuppressionUsesCausalIdentity(string scenario)
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            var teardown = new IOException("Synthetic source teardown");
            using var sourceStream = new GatedThrowingReadStream(teardown, PartialObservedHead.ToArray());
            PipeReader input = PipeReader.Create(sourceStream);
            var output = new Pipe();
            var original = new TestDuplexPipe(input, output.Writer);
            var context = new DefaultConnectionContext("execution-failure")
            {
                Transport = original,
            };
            Exception executionFailure = scenario switch
            {
                "fresh" =>
                    new IOException(teardown.Message),
                "wrapper" =>
                    new InvalidOperationException("Synthetic teardown wrapper", teardown),
                "unrelated-oce" =>
                    new OperationCanceledException("Synthetic unrelated cancellation"),
                "aggregate-related" =>
                    new AggregateException(
                        teardown,
                        new InvalidOperationException("Synthetic teardown wrapper", teardown)),
                "empty-aggregate" =>
                    new AggregateException(),
                "mixed-aggregate" =>
                    new AggregateException(
                        teardown,
                        new InvalidOperationException("Synthetic unrelated aggregate failure")),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async connection =>
                    {
                        await DrainObservedPrefixAsync(connection, budget, startingReservation);
                        await sourceStream.Started;
                        sourceStream.Release();
                        try
                        {
                            _ = await connection.Transport.Input.ReadAsync();
                        }
                        catch (IOException exception)
                        {
                            Assert.Same(teardown, exception);
                        }
                        ExceptionDispatchInfo.Throw(executionFailure);
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                if (scenario is "wrapper" or "aggregate-related")
                {
                    await WaitForOwnedOperationAsync(running, "wrapped source teardown");
                }
                else
                {
                    Exception propagated =
                        await Assert.ThrowsAnyAsync<Exception>(
                            () => WaitForOwnedOperationAsync(running, "unrelated source teardown failure"));
                    Assert.Same(executionFailure, propagated);
                }
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register("execution-failure", policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister("execution-failure");
                Assert.Equal(startingReservation, budget.ReservedBytes);
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }

        [Fact]
        public async Task MiddlewareExecutionCancellationIsSuppressedByPumpStopCancellation()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            var pumpCancellation = new OperationCanceledException("Synthetic pump cancellation");
            using var sourceStream =
                new CancellationTriggeredThrowingReadStream(pumpCancellation, PartialObservedHead.ToArray());
            PipeReader input = PipeReader.Create(sourceStream);
            var output = new Pipe();
            var original = new TestDuplexPipe(input, output.Writer);
            const string ConnectionId = "execution-cancellation";
            var context = new DefaultConnectionContext(ConnectionId)
            {
                Transport = original,
            };
            var executionCancellation = new OperationCanceledException("Synthetic next cancellation");
            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async _ =>
                    {
                        await DrainObservedPrefixAsync(context, budget, startingReservation);
                        await sourceStream.Started;
                        ExceptionDispatchInfo.Throw(executionCancellation);
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                await WaitForOwnedOperationAsync(running, "execution cancellation with pump stop");
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register(ConnectionId, policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister(ConnectionId);
                Assert.Equal(startingReservation, budget.ReservedBytes);
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }

        [Fact]
        public async Task MiddlewareExecutionFailureSurvivesPumpStopCancellation()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            var inputPipe = new Pipe();
            await inputPipe.Writer.WriteAsync(PartialObservedHead);
            var output = new Pipe();
            var original = new TestDuplexPipe(inputPipe.Reader, output.Writer);
            const string ConnectionId = "execution-failure-stop";
            var context = new DefaultConnectionContext(ConnectionId)
            {
                Transport = original,
            };
            var executionFailure = new InvalidOperationException("Synthetic next failure");
            Task running =
                RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    async connection =>
                    {
                        await DrainObservedPrefixAsync(connection, budget, startingReservation);
                        ExceptionDispatchInfo.Throw(executionFailure);
                    },
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                InvalidOperationException propagated =
                    await Assert.ThrowsAsync<InvalidOperationException>(
                        () => WaitForOwnedOperationAsync(running, "execution failure with pump stop"));
                Assert.Same(executionFailure, propagated);
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register(ConnectionId, policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister(ConnectionId);
                Assert.Equal(startingReservation, budget.ReservedBytes);
            }
            finally
            {
                context.Abort();
                inputPipe.Reader.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, inputPipe.Reader, output);
                await inputPipe.Writer.CompleteAsync();
            }
        }

        [Theory]
        [InlineData("execution-nonfatal-first")]
        [InlineData("pump-nonfatal-first")]
        public async Task MiddlewareFatalFailureOutranksNonFatalFailure(string scenario)
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            bool executionFirst = scenario == "execution-nonfatal-first";
            Exception pumpFailure =
                executionFirst
                    ? new OutOfMemoryException("Synthetic pump fatal failure")
                    : new InvalidOperationException("Synthetic pump failure");
            Exception executionFailure =
                executionFirst
                    ? new InvalidOperationException("Synthetic execution failure")
                    : new OutOfMemoryException("Synthetic execution fatal failure");
            Stream sourceStream;
            Task sourceStarted;
            Action releaseSource;
            if (executionFirst)
            {
                var source = new CancellationTriggeredThrowingReadStream(pumpFailure, PartialObservedHead.ToArray());
                sourceStream = source;
                sourceStarted = source.Started;
                releaseSource = null;
            }
            else
            {
                var source = new GatedThrowingReadStream(pumpFailure, PartialObservedHead.ToArray());
                sourceStream = source;
                sourceStarted = source.Started;
                releaseSource = source.Release;
            }
            using (sourceStream)
            {
                PipeReader input = PipeReader.Create(sourceStream);
                var output = new Pipe();
                string connectionId = "precedence-middleware-" + scenario;
                var original = new TestDuplexPipe(input, output.Writer);
                var context = new DefaultConnectionContext(connectionId)
                {
                    Transport = original,
                };
                ConnectionDelegate next;
                if (executionFirst)
                {
                    next = async _ =>
                    {
                        await DrainObservedPrefixAsync(context, budget, startingReservation);
                        ExceptionDispatchInfo.Throw(executionFailure);
                    };
                }
                else
                {
                    next = async connection =>
                    {
                        await DrainObservedPrefixAsync(connection, budget, startingReservation);
                        await sourceStarted;
                        releaseSource();
                        try
                        {
                            _ = await connection.Transport.Input.ReadAsync();
                        }
                        catch (InvalidOperationException exception)
                        {
                            Assert.Same(pumpFailure, exception);
                        }
                        ExceptionDispatchInfo.Throw(executionFailure);
                    };
                }
                Task running =
                    RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    next,
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                OutOfMemoryException propagated =
                    await Assert.ThrowsAsync<OutOfMemoryException>(
                        () => WaitForOwnedOperationAsync(running, "fatal-precedence middleware"));
                Assert.Same(executionFirst ? pumpFailure : executionFailure, propagated);
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register(connectionId, policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister(connectionId);
                Assert.Equal(startingReservation, budget.ReservedBytes);
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }
        }

        [Theory]
        [InlineData("execution-first")]
        [InlineData("pump-first")]
        public async Task MiddlewareFirstFatalFailureIsPreserved(string scenario)
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default;
            var budget = new ProxyRequestBufferBudget(policy);
            long startingReservation = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            bool executionFirst = scenario == "execution-first";
            var first = new OutOfMemoryException("Synthetic first fatal failure");
            var second = new InvalidProgramException("Synthetic second fatal failure");
            Exception pumpFailure = executionFirst ? second : first;
            Exception executionFailure = executionFirst ? first : second;
            Stream sourceStream;
            Task sourceStarted;
            Action releaseSource;
            if (executionFirst)
            {
                var source = new CancellationTriggeredThrowingReadStream(pumpFailure, PartialObservedHead.ToArray());
                sourceStream = source;
                sourceStarted = source.Started;
                releaseSource = null;
            }
            else
            {
                var source = new GatedThrowingReadStream(pumpFailure, PartialObservedHead.ToArray());
                sourceStream = source;
                sourceStarted = source.Started;
                releaseSource = source.Release;
            }
            using (sourceStream)
            {
                PipeReader input = PipeReader.Create(sourceStream);
                var output = new Pipe();
                string connectionId = "first-fatal-middleware-" + scenario;
                var original = new TestDuplexPipe(input, output.Writer);
                var context = new DefaultConnectionContext(connectionId)
                {
                    Transport = original,
                };
                ConnectionDelegate next;
                if (executionFirst)
                {
                    next = async _ =>
                    {
                        await DrainObservedPrefixAsync(context, budget, startingReservation);
                        ExceptionDispatchInfo.Throw(executionFailure);
                    };
                }
                else
                {
                    next = async connection =>
                    {
                        await DrainObservedPrefixAsync(connection, budget, startingReservation);
                        await sourceStarted;
                        releaseSource();
                        try
                        {
                            _ = await connection.Transport.Input.ReadAsync();
                        }
                        catch (OutOfMemoryException exception)
                        {
                            Assert.Same(pumpFailure, exception);
                        }
                        ExceptionDispatchInfo.Throw(executionFailure);
                    };
                }
                Task running =
                    RawHttp1ConnectionMiddleware.RunAsync(
                    context,
                    next,
                    rawRequests,
                    policy,
                    policy.MaxHeaderBytes,
                    tls: false);
            try
            {
                Exception propagated =
                    await Assert.ThrowsAnyAsync<Exception>(
                        () => WaitForOwnedOperationAsync(running, "first fatal middleware"));
                Assert.Same(first, propagated);
                Assert.Same(original, context.Transport);
                RawHttp1RequestParser replacement = rawRequests.Register(connectionId, policy);
                Assert.NotNull(replacement);
                rawRequests.Unregister(connectionId);
                Assert.Equal(startingReservation, budget.ReservedBytes);
            }
            finally
            {
                context.Abort();
                input.CancelPendingRead();
                output.Reader.CancelPendingRead();
                await CompleteOwnedRunFixtureAsync(running, input, output);
            }
        }
        }

        [Fact]
        public async Task PumpCancellationDoesNotFailObservationAndReleasesSharedBudget()
        {
            var failures = new List<string>();
            ProxyRequestBufferBudget budget = ProxyRequestBufferBudget.Shared;
            long starting = budget.ReservedBytes;
            var rawRequests = new RawHttp1RequestRegistry((_, message) => failures.Add(message), budget);
            RawHttp1RequestParser parser = rawRequests.Register("pump-cancellation", ProxyRequestReadPolicy.Default);
            Assert.True(parser.Observe("GET /partial HTTP/1.1\r\n"u8));
            Assert.True(budget.ReservedBytes > starting);
            using var sourceStream = new ThrowingReadStream(new OperationCanceledException());
            PipeReader source = PipeReader.Create(sourceStream);
            var destination = new Pipe();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () =>
                    WaitForOwnedOperationAsync(
                        RawHttp1ConnectionMiddleware.PumpAsync(source, destination.Writer, parser, cancellation.Token),
                        "canceled pump"));
            Assert.Empty(failures);
            rawRequests.Unregister("pump-cancellation");
            Assert.Equal(starting, budget.ReservedBytes);
            await destination.Reader.CompleteAsync();
            await source.CompleteAsync();
        }

        [Theory]
        [InlineData("aborted")]
        [InlineData("nested-reset")]
        [InlineData("bare-io")]
        public async Task PumpSourceTransportFailuresAreTeardownWithoutObserverFailure(string scenario)
        {
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message));
            RawHttp1RequestParser parser = rawRequests.Register("pump-abort", ProxyRequestReadPolicy.Default);
            Assert.True(parser.Observe("GET /partial HTTP/1.1\r\n"u8));
            Exception failure = scenario switch
            {
                "aborted" =>
                    new ConnectionAbortedException(),
                "nested-reset" =>
                    new InvalidOperationException(
                        "TLS transport failure",
                        new InvalidOperationException(
                            "Nested transport failure",
                            new SocketException((int)SocketError.ConnectionReset))),
                "bare-io" =>
                    new IOException("TLS EOF in the middle of a record"),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            using var sourceStream = new ThrowingReadStream(failure);
            PipeReader source = PipeReader.Create(sourceStream);
            var destination = new Pipe();

            Exception propagated =
                await Assert.ThrowsAnyAsync<Exception>(
                () =>
                    WaitForOwnedOperationAsync(
                        RawHttp1ConnectionMiddleware.PumpAsync(
                            source,
                            destination.Writer,
                            parser,
                            CancellationToken.None),
                        "source teardown pump"));
            Assert.Same(failure, propagated);
            Assert.Empty(diagnostics);
            Assert.Equal(RawHttp1RequestObservationFailure.None, parser.Failure);
            await Assert.ThrowsAnyAsync<Exception>(
                async () => await destination.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            rawRequests.Unregister("pump-abort");
            await destination.Reader.CompleteAsync();
            await source.CompleteAsync();
        }

        [Fact]
        public void ObserverBudgetFailureIsAttributedToTheAffectedSequence()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxAggregateBufferedBytes = 1024,
            };
            var budget = new ProxyRequestBufferBudget(policy);
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            RawHttp1RequestParser parser = rawRequests.Register("budget-sequence", policy);
            Assert.False(
                parser.Observe(
                    Encoding.ASCII.GetBytes(
                        "GET /one HTTP/1.1\r\n" + "Host: example.test\r\n\r\n" + "GET /two HTTP/1.1\r\n" +
                        "Host: example.test\r\n" +
                        "X-Pad: " +
                        new string('a', 2048))));
            Assert.True(
                rawRequests.TryConsume(
                    ObservedContext("budget-sequence", "GET", "/one"),
                    out RawHttp1RequestObservation first));
            Assert.False(first.Failed);
            first.Dispose();

            Assert.False(
                rawRequests.TryConsume(
                    ObservedContext("budget-sequence", "GET", "/two"),
                    out _,
                    out RawHttp1RequestObservationFailure failure));
            Assert.Equal(RawHttp1RequestObservationFailure.BufferBudgetExhausted, failure);
            rawRequests.Unregister("budget-sequence");
            Assert.Equal(0, budget.ReservedBytes);
        }

        [Fact]
        public async Task BudgetRefusalWithoutTunnelUsesUnknownDiagnosticConnection()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxAggregateBufferedBytes = 128,
            };
            var budget = new ProxyRequestBufferBudget(policy);
            var rawRequests = new RawHttp1RequestRegistry((_, _) => { }, budget);
            RawHttp1RequestParser parser = rawRequests.Register("unknown-budget", policy);
            Assert.False(parser.Observe("GET /budget HTTP/1.1\r\n"u8));
            var diagnosticConnections = new List<int>();
            var egress = new CountingEgress();
            var application =
                new InterceptedProxyApplication(
                    new WebServiceProxy(),
                    egress,
                    new InterceptedTunnelRegistry(),
                    requestReadPolicy: policy,
                    requestBufferBudget: budget,
                    logObserver: (connectionId, level, _) =>
                    {
                        if (level == LogLevel.WARN)
                        {
                            diagnosticConnections.Add(connectionId);
                        }
                    },
                    rawHttp1Requests: rawRequests);
            DefaultHttpContext context = ObservedContext("unknown-budget", "GET", "/budget");
            context.Request.Scheme = "https";
            context.Response.Body = new MemoryStream();

            await application.InvokeAsync(context);

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            Assert.Equal(0, Assert.Single(diagnosticConnections));
            Assert.Equal(0, egress.Requests);
            rawRequests.Unregister("unknown-budget");
            Assert.Equal(0, budget.ReservedBytes);
        }

        [Fact]
        public void GrowingParserBufferChargesCoexistingCapacities()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxAggregateBufferedBytes = 1200,
            };
            var budget = new ProxyRequestBufferBudget(policy);
            var failures = new List<string>();
            using (var parser = new RawHttp1RequestParser(policy, _ => { }, failures.Add, bufferBudget: budget))
            {
                Assert.False(parser.Observe(new byte[600]));
                Assert.Equal(RawHttp1RequestObservationFailure.BufferBudgetExhausted, parser.Failure);
            }

            Assert.Single(failures);
            Assert.Equal(0, budget.ReservedBytes);
        }

        [Fact]
        public void EnsureBufferAllocationFailureReleasesReservation()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxAggregateBufferedBytes = 2000,
            };
            var budget = new ProxyRequestBufferBudget(policy);
            var failure = new OutOfMemoryException("Synthetic buffer allocation failure");
            RawHttp1RequestParser.BufferAllocatorOverride = _ => throw failure;
            try
            {
                using var parser = new RawHttp1RequestParser(policy, _ => { }, _ => { }, bufferBudget: budget);

                OutOfMemoryException propagated =
                    Assert.Throws<OutOfMemoryException>(() => parser.Observe(new byte[1]));
                Assert.Same(failure, propagated);
                Assert.Equal(0, budget.ReservedBytes);
            }
            finally
            {
                RawHttp1RequestParser.BufferAllocatorOverride = null;
            }
        }

        [Fact]
        public void ParserGrowthReleasesSupersededCapacity()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxAggregateBufferedBytes = 2000,
            };
            var budget = new ProxyRequestBufferBudget(policy);
            using (var parser = new RawHttp1RequestParser(policy, _ => { }, _ => { }, bufferBudget: budget))
            {
                Assert.True(parser.Observe(new byte[600]));
                Assert.True(budget.TryReserve(500, out ProxyRequestBufferLease concurrent));
                concurrent.Dispose();
            }

            Assert.Equal(0, budget.ReservedBytes);
        }

        [Fact]
        public void QueueOverflowStopsAllocationAndPreservesEarlierHead()
        {
            ProxyRequestReadPolicy policy = ProxyRequestReadPolicy.Default with
            {
                MaxAggregateBufferedBytes = 4096,
            };
            var budget = new ProxyRequestBufferBudget(policy);
            var diagnostics = new List<string>();
            var rawRequests = new RawHttp1RequestRegistry((_, message) => diagnostics.Add(message), budget);
            RawHttp1RequestParser parser = rawRequests.Register("queue-overflow", policy, maximumHeadBytes: 4096);
            Assert.True(parser.Observe("GET /one HTTP/1.1\r\n"u8 + "Host: example.test\r\n\r\n"u8));
            long firstReservation = budget.ReservedBytes;

            Assert.False(parser.Observe("GET /two HTTP/1.1\r\n"u8 + "Host: example.test\r\n\r\n"u8));
            Assert.Equal(RawHttp1RequestObservationFailure.Rejected, parser.Failure);
            long stoppedReservation = budget.ReservedBytes;
            Assert.True(stoppedReservation < firstReservation);
            Assert.True(stoppedReservation > 0);
            Assert.False(parser.Observe(new byte[16 * 1024]));
            Assert.Equal(stoppedReservation, budget.ReservedBytes);

            Assert.True(
                rawRequests.TryConsume(
                    ObservedContext("queue-overflow", "GET", "/one"),
                    out RawHttp1RequestObservation first));
            Assert.False(first.Failed);
            first.Dispose();
            Assert.Equal(0, budget.ReservedBytes);
            Assert.False(rawRequests.TryConsume(ObservedContext("queue-overflow", "GET", "/two"), out _));
            Assert.Single(diagnostics);
            rawRequests.Unregister("queue-overflow");
            Assert.Equal(0, budget.ReservedBytes);
        }

        private sealed class CountingEgress : ICaptureEgress
        {
            internal int Requests { get; private set; }
            internal int WebSocketRequests { get; private set; }

            public EgressProvenance Provenance => EgressProvenance.Direct;
            public TimeSpan Timeout => TimeSpan.FromSeconds(1);

            public bool IsGatewayLoop(IEnumerable<string> via) => false;

            public Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                HttpCompletionOption completionOption,
                CancellationToken cancellationToken)
            {
                Requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            public Task<ClientWebSocket> OpenWebSocketAsync(
                Uri uri,
                IReadOnlyList<KeyValuePair<string, string>> headers,
                IReadOnlyList<string> subProtocols,
                CancellationToken cancellationToken)
            {
                WebSocketRequests++;
                throw new NotSupportedException();
            }

            public Task<CaptureEgressTunnel> OpenTunnelAsync(
                OriginAuthority authority,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private static DefaultHttpContext ObservedContext(string connectionId, string method, string target)
        {
            var context = new DefaultHttpContext();
            context.Connection.Id = connectionId;
            context.Request.Protocol = "HTTP/1.1";
            context.Request.Method = method;
            context.Request.Path = target;
            context.Request.Host = new HostString("example.test");
            context.Features.Get<IHttpRequestFeature>().RawTarget = target;
            return context;
        }

        private static bool IsKestrelHeaderNameByte(byte value) =>
            value is >= 0x01 and <= 0x7f && value is not (0x09 or 0x0a or 0x0d or 0x20 or (byte)':');

        private static byte[] NameByteRequest(byte value, bool trailer)
        {
            byte[] prefix =
                Encoding.ASCII.GetBytes(
                    trailer
                        ? "POST /trailers HTTP/1.1\r\n" + "Host: example.test\r\n" +
                            "Transfer-Encoding: chunked\r\n\r\n" +
                            "0\r\nX"
                        : "GET /headers HTTP/1.1\r\n" + "Host: example.test\r\nX");
            byte[] suffix = Encoding.ASCII.GetBytes("Y: 1\r\n\r\n");
            return prefix.Concat(new[]
            {
                value,
            })
                .Concat(suffix)
                .ToArray();
        }

        private static async Task WaitForOwnedOperationAsync(Task operation, string name)
        {
            try
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException($"{name} did not complete within 5 seconds.", exception);
            }
        }

        private static async Task DrainObservedPrefixAsync(
            ConnectionContext connection,
            ProxyRequestBufferBudget budget,
            long startingReservation)
        {
            ReadResult result =
                await connection.Transport.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Buffer.IsEmpty);
            Assert.True(budget.ReservedBytes > startingReservation);
            Assert.True(budget.PeakReservedBytes > 0);
            connection.Transport.Input.AdvanceTo(result.Buffer.End);
        }

        private static async Task CompleteOwnedRunFixtureAsync(Task running, PipeReader input, Pipe output)
        {
            try
            {
                await running.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
            }
            try
            {
                await input.CompleteAsync();
            }
            catch (Exception)
            {
            }
            try
            {
                await output.Writer.CompleteAsync();
            }
            catch (Exception)
            {
            }
            try
            {
                await output.Reader.CompleteAsync();
            }
            catch (Exception)
            {
            }
            if (!running.IsCompleted)
            {
                try
                {
                    await running.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException exception)
                {
                    throw new TimeoutException("Owned middleware work did not stop after fixture cleanup.", exception);
                }
                catch (Exception)
                {
                }
            }
        }

        private static DefaultHttpContext UpgradeContext(
            string connectionId,
            bool webSocket = false,
            string target = "/up")
        {
            DefaultHttpContext context = ObservedContext(connectionId, "GET", target);
            context.Request.Headers.Connection = "Upgrade";
            context.Request.Headers.Upgrade = webSocket ? "websocket" : "h2c";
            return context;
        }

        private sealed class TestWebSocketFeature : IHttpWebSocketFeature
        {
            public bool IsWebSocketRequest => true;

            public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => throw new NotSupportedException();
        }

        private sealed class TrackingRequestLifetimeFeature : IHttpRequestLifetimeFeature
        {
            public bool Aborted { get; private set; }

            public CancellationToken RequestAborted
            {
                get;
                set;
            }

            public void Abort()
            {
                Aborted = true;
            }
        }

        private sealed class ThrowingReadStream : MemoryStream
        {
            private readonly Exception _exception;

            internal ThrowingReadStream(Exception exception)
            {
                _exception = exception;
            }

            public override Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken) => Task.FromException<int>(_exception);

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default) => ValueTask.FromException<int>(_exception);
        }

        private sealed class GatedThrowingReadStream : MemoryStream
        {
            private readonly Exception _exception;
            private readonly byte[] _prefix;
            private bool _prefixDelivered;
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal GatedThrowingReadStream(Exception exception, byte[] prefix = null)
            {
                _exception = exception;
                _prefix = prefix ?? Array.Empty<byte>();
            }

            internal Task Started => _started.Task;
            internal void Release() => _release.TrySetResult();

            public override Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken) =>
                ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken);

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default) => new(ReadCoreAsync(buffer, cancellationToken));

            private async Task<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                if (!_prefixDelivered && _prefix.Length != 0)
                {
                    _prefixDelivered = true;
                    int count = Math.Min(buffer.Length, _prefix.Length);
                    _prefix.AsSpan(0, count).CopyTo(buffer.Span);
                    Array.Clear(_prefix);
                    return count;
                }
                _started.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
                return await Task.FromException<int>(_exception);
            }
        }

        private sealed class CancellationTriggeredThrowingReadStream : MemoryStream
        {
            private readonly Exception _exception;
            private readonly byte[] _prefix;
            private bool _prefixDelivered;
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal CancellationTriggeredThrowingReadStream(Exception exception, byte[] prefix = null)
            {
                _exception = exception;
                _prefix = prefix ?? Array.Empty<byte>();
            }

            internal Task Started => _started.Task;

            public override Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken) =>
                ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken);

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default) => new(ReadCoreAsync(buffer, cancellationToken));

            private async Task<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                if (!_prefixDelivered && _prefix.Length != 0)
                {
                    _prefixDelivered = true;
                    int count = Math.Min(buffer.Length, _prefix.Length);
                    _prefix.AsSpan(0, count).CopyTo(buffer.Span);
                    Array.Clear(_prefix);
                    return count;
                }
                _started.TrySetResult();
                var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => canceled.TrySetResult());
                await canceled.Task;
                return await Task.FromException<int>(_exception);
            }
        }

        private sealed class ThrowingPipeWriter : PipeWriter
        {
            private readonly Exception _flushFailure;
            private readonly Exception _completionFailure;
            private readonly Exception _fallbackFailure;
            private readonly byte[] _buffer = new byte[64 * 1024];
            private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _written;

            internal ThrowingPipeWriter(
                Exception flushFailure,
                Exception completionFailure = null,
                Exception fallbackFailure = null)
            {
                _flushFailure = flushFailure;
                _completionFailure = completionFailure;
                _fallbackFailure = fallbackFailure;
            }

            internal Exception CompletionFailure { get; private set; }
            internal int CompleteAttempts { get; private set; }
            internal int CompleteAsyncAttempts { get; private set; }
            internal Task Completed => _completed.Task;

            public override void Advance(int bytes)
            {
                _written = checked(_written + bytes);
            }

            public override void CancelPendingFlush()
            {
            }

            public override void Complete(Exception exception = null)
            {
                CompleteAttempts++;
                if (_fallbackFailure != null)
                {
                    ExceptionDispatchInfo.Throw(_fallbackFailure);
                }
                CompletionFailure = exception;
                _completed.TrySetResult();
            }

            public override ValueTask CompleteAsync(Exception exception = null)
            {
                CompleteAsyncAttempts++;
                if (_completionFailure != null)
                {
                    return new ValueTask(Task.FromException(_completionFailure));
                }
                CompletionFailure = exception;
                _completed.TrySetResult();
                return ValueTask.CompletedTask;
            }

            public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            {
                return _flushFailure == null
                    ? ValueTask.FromResult(new FlushResult(isCanceled: false, isCompleted: false))
                    : ValueTask.FromException<FlushResult>(_flushFailure);
            }

            public override Memory<byte> GetMemory(int sizeHint = 0)
            {
                return _buffer.AsMemory(_written);
            }

            public override Span<byte> GetSpan(int sizeHint = 0)
            {
                return _buffer.AsSpan(_written);
            }
        }

        private sealed class TestDuplexPipe(PipeReader input, PipeWriter output) : IDuplexPipe
        {
            public PipeReader Input { get; } = input;
            public PipeWriter Output { get; } = output;
        }

        private sealed class GatedBodyStream : Stream
        {
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Started => _started.Task;

            internal void Release() => _release.TrySetResult();

            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                _started.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
                return 0;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Release();
                }
                base.Dispose(disposing);
            }
        }
    }
}
