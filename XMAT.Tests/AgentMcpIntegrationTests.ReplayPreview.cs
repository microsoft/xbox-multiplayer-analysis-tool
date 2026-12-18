// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XMAT.AgentAccess;
using XMAT.ApplicationServices;
using XMAT.Models;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;

namespace XMAT.Tests
{
    // xmat_preview_replay through a real client on both policy hosts: closed, bounded replies of fixed words and checked
    // references, never the request. Nothing is sent, read, acquired or kept, so the loopback origin records nothing.
    public partial class AgentMcpIntegrationTests
    {
        private const string PreviewTool = "xmat_preview_replay";

        // In every supplied candidate; never in anything the host returns or logs.
        private const string PreviewCanary = "previewcanary";
        private const string PreviewCanaryAddress = "198.51.100.73";

        // The reply's closed set of members, in ordinal order.
        private static readonly string[] PreviewMembers =
        [
            "binding", "body", "code", "dataSharing", "executionChecks", "httpVersion", "maxRedirects", "originChange",
            "requiredConsents", "responseLimitBytes", "route", "sends", "sequence", "state", "timeoutSeconds",
            "undeterminedChecks", "unsafeMethod", "verification",
        ];

        [Fact]
        public void LegacyHostsHaveNoReplayPreviewTool()
        {
            _application.Run(_ =>
            {
                var host = new AgentAccessHost(new CaptureAppModel(), Dispatcher.CurrentDispatcher);
                McpClient client = null;
                try
                {
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Assert.DoesNotContain(Complete(client.ListToolsAsync().AsTask()), item => item.Name == PreviewTool);
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        // Composed or raw, in each sharing view and action level: nothing the candidate named reaches the reply, text,
        // trace or log, nothing reaches the origin, and no resource or classification is left behind.
        [Theory]
        [InlineData(false, false, true)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public void ASuppliedCandidateIsCheckedAndNothingIsSent(bool headless, bool fullControl, bool complete)
        {
            WithPreviewHost(headless, fullControl, complete, fixture =>
            {
                var client = fixture.Client;
                var origin = Complete(LoopbackOrigin.StartAsync());
                var traced = new StringWriter();
                using var listener = new TextWriterTraceListener(traced);
                var marker = LogMarker();
                Trace.Listeners.Add(listener);
                var hashes = new List<string>();
                try
                {
                    var tool = Complete(client.ListToolsAsync().AsTask()).Single(item => item.Name == PreviewTool).ProtocolTool;
                    Assert.True(tool.Annotations.ReadOnlyHint);
                    Assert.False(tool.Annotations.DestructiveHint);
                    Assert.True(tool.Annotations.IdempotentHint);
                    Assert.False(tool.Annotations.OpenWorldHint);

                    object[] headers =
                    [
                        new { name = "X-Canary", value = "XMATPREVIEWCANARYHEADER" },
                        new { name = "If-None-Match", value = "\"v1\"" },
                        new { name = "X-Canary", value = "again" },
                    ];
                    var numbered = ParsedCandidate("GET", origin.Url("/XMATPREVIEWCANARY/#"), headers, sequence: "1-3");
                    var sequence = PreviewContent(client, new
                    {
                        candidate = numbered,
                        options = new { repeat = 2, unconditional = true, timeoutSeconds = 45, maxResponseBytes = 1048576, maxRedirects = 3 },
                        route = new { kind = "direct" },
                    });
                    Assert.Equal("previewed", sequence.GetProperty("state").GetString());
                    Assert.Equal(JsonValueKind.Null, sequence.GetProperty("code").ValueKind);
                    Assert.Equal(6, sequence.GetProperty("sends").GetInt32());
                    Assert.Equal("{\"start\":1,\"end\":3,\"width\":0,\"count\":3}", sequence.GetProperty("sequence").GetRawText());
                    Assert.False(sequence.GetProperty("unsafeMethod").GetBoolean());
                    Assert.Equal("notApplicable", sequence.GetProperty("originChange").GetString());
                    Assert.Empty(Strings(sequence, "requiredConsents"));
                    Assert.Empty(Strings(sequence, "undeterminedChecks"));
                    Assert.Equal(
                        ("auto", 3, 45, 1048576L),
                        (sequence.GetProperty("httpVersion").GetString(), sequence.GetProperty("maxRedirects").GetInt32(),
                            sequence.GetProperty("timeoutSeconds").GetInt32(), sequence.GetProperty("responseLimitBytes").GetInt64()));
                    Assert.Equal("{\"requested\":false,\"baseline\":\"notApplicable\"}", sequence.GetProperty("verification").GetRawText());
                    Assert.Equal("{\"encoding\":\"utf8\",\"bytes\":0,\"complete\":true}", sequence.GetProperty("body").GetRawText());
                    Assert.Equal("{\"kind\":\"direct\",\"observation\":null}", sequence.GetProperty("route").GetRawText());
                    Assert.Equal(
                        "{\"kind\":\"candidate\",\"candidate\":\"parsed\",\"resultId\":null,\"rowOffset\":null,\"sourceId\":null," +
                            "\"snapshotId\":null,\"captureEpoch\":null}",
                        sequence.GetProperty("binding").GetRawText());
                    Assert.Equal(
                        new[] { "routeBinding=notApplicable", "selfLoop=notApplicable", "credentials=notApplicable", "tlsNetworkReachability=deferred" },
                        Checks(sequence));

                    const string Body = "XMATPREVIEWCANARYBODY";
                    hashes.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Body))));
                    var unsafeRequest = PreviewContent(client, new
                    {
                        candidate = ParsedCandidate(
                            "XMATPREVIEWCANARY", "https://previewcanary.example/XMATPREVIEWCANARYPATH?token=XMATPREVIEWCANARYQUERY",
                            [new { name = "X-Canary", value = "XMATPREVIEWCANARYHEADER" }], "base64",
                            Convert.ToBase64String(Encoding.UTF8.GetBytes(Body))),
                        route = new { kind = "connectTo", connectTo = PreviewCanaryAddress + ":443", clientCertificateConfigured = true },
                    });
                    Assert.Equal("previewed", unsafeRequest.GetProperty("state").GetString());
                    Assert.True(unsafeRequest.GetProperty("unsafeMethod").GetBoolean());
                    Assert.Equal(new[] { "unsafeMethod", "connectTo", "clientCertificate" }, Strings(unsafeRequest, "requiredConsents"));
                    Assert.Equal("{\"encoding\":\"base64\",\"bytes\":21,\"complete\":true}", unsafeRequest.GetProperty("body").GetRawText());
                    Assert.Equal("credentials=deferred", Checks(unsafeRequest)[2]);

                    // A refusal of the request is its fixed code; nothing that only a valid request has is described.
                    var refused = PreviewContent(client, new
                    {
                        candidate = ParsedCandidate("GET", "https://previewcanary.example/"),
                        route = new { kind = "connectTo", connectTo = PreviewCanaryAddress + ":443", windowsAuthConfigured = true },
                    });
                    Assert.Equal(("invalid", ReplayOperation.WindowsAuthConnectToCode),
                        (refused.GetProperty("state").GetString(), refused.GetProperty("code").GetString()));
                    foreach (var unknown in new[] { "sends", "sequence", "unsafeMethod", "httpVersion", "maxRedirects", "timeoutSeconds", "responseLimitBytes" })
                        Assert.Equal(JsonValueKind.Null, refused.GetProperty(unknown).ValueKind);
                    Assert.Empty(Strings(refused, "requiredConsents"));

                    var verified = PreviewContent(client, new { candidate = numbered, options = new { verifyDiff = true }, route = new { kind = "direct" } });
                    Assert.Equal(("invalid", ReplayOperation.PreviewBaselineRequiredCode),
                        (verified.GetProperty("state").GetString(), verified.GetProperty("code").GetString()));
                    Assert.Equal("{\"requested\":true,\"baseline\":\"notApplicable\"}", verified.GetProperty("verification").GetRawText());

                    var target = "http://127.0.0.1:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var raw = "POST /XMATPREVIEWCANARY HTTP/1.1\r\nHost: 127.0.0.1:" +
                        origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        "\r\nContent-Length: 0\r\n\r\nXMATPREVIEWCANARYRAW";
                    Assert.True(ReplayRawTarget.TryParse(target, out ReplayRawTarget rawTarget));
                    hashes.Add(RawRequest.FromBytes(rawTarget, Encoding.ASCII.GetBytes(raw), true, CancellationToken.None).Image.Sha256);
                    var image = PreviewContent(client, new { candidate = RawCandidate(target, raw, fixContentLength: true), route = new { kind = "direct" } });
                    Assert.Equal(
                        ("previewed", 1, true, "1.1"),
                        (image.GetProperty("state").GetString(), image.GetProperty("sends").GetInt32(),
                            image.GetProperty("unsafeMethod").GetBoolean(), image.GetProperty("httpVersion").GetString()));
                    Assert.Equal(new[] { "unsafeMethod", "raw" }, Strings(image, "requiredConsents"));
                    Assert.Equal("{\"encoding\":\"raw\",\"bytes\":20,\"complete\":true}", image.GetProperty("body").GetRawText());
                    Assert.Equal("raw", image.GetProperty("binding").GetProperty("candidate").GetString());
                    foreach (var reply in new[] { sequence, unsafeRequest, refused, verified, image })
                    {
                        Assert.DoesNotContain(PreviewCanaryAddress, reply.GetRawText(), StringComparison.Ordinal);
                        Assert.All(hashes, hash => Assert.DoesNotContain(hash, reply.GetRawText(), StringComparison.OrdinalIgnoreCase));
                    }

                    Assert.Empty(origin.Requests);
                    Assert.Empty(fixture.Host.Runtime.GetOwnedResources());
                    Assert.False(fixture.Host.HasReplyClassification(fixture.Owner));
                }
                finally
                {
                    Trace.Listeners.Remove(listener);
                    Finish(origin.DisposeAsync().AsTask());
                }
                listener.Flush();
                var logged = traced + LoggedSince(marker);
                Assert.DoesNotContain(PreviewCanary, logged, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(PreviewCanaryAddress, logged, StringComparison.Ordinal);
                Assert.All(hashes, hash => Assert.DoesNotContain(hash, logged, StringComparison.OrdinalIgnoreCase));
            });
        }

        // Another shape is only InvalidRequest and an exceeded bound only LimitExceeded, echoing nothing. Bounds are exact:
        // a decoded body at the bound passes and one byte more does not; a raw request is bounded after Fix Content-Length.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MalformedOrOversizedRequestsGetOnlyFixedErrors(bool headless)
        {
            WithPreviewHost(headless, true, true, fixture =>
            {
                var client = fixture.Client;
                const string Route = "\"route\":{\"kind\":\"direct\"}";
                const string Body = "\"body\":{\"encoding\":\"utf8\",\"value\":\"XMATPREVIEWCANARY\"}";
                const string Url = "\"url\":\"http://127.0.0.1:9/XMATPREVIEWCANARY\"";
                string Parsed(string members) => "{\"candidate\":{\"parsed\":{" + members + "}}," + Route + "}";
                var malformed = new[]
                {
                    "\"XMATPREVIEWCANARY\"",
                    "[]",
                    "{" + Route + "}",
                    "{\"candidate\":{\"parsed\":{\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body + "}},\"projectedRecord\":{}," + Route + "}",
                    Parsed("\"method\":\"GET\",\"method\":\"XMATPREVIEWCANARY\"," + Url + ",\"headers\":[]," + Body),
                    Parsed("\"method\":\"GET\",\"\\u006dethod\":\"XMATPREVIEWCANARY\"," + Url + ",\"headers\":[]," + Body),
                    Parsed("\"Method\":\"GET\"," + Url + ",\"headers\":[]," + Body),
                    Parsed("\"method\":\"GET\",\"url\":null,\"headers\":[]," + Body),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":{}," + Body),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body + ",\"XMATPREVIEWCANARY\":1"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[],\"body\":{\"encoding\":\"utf16\",\"value\":\"\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[],\"body\":{\"encoding\":\"base64\",\"value\":\"XMATPREVIEWCANARY!\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[{\"name\":\"X-Canary\",\"value\":\"a\\r\\nX-Injected: XMATPREVIEWCANARY\"}]," + Body),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[{\"name\":\"X-Canary:XMATPREVIEWCANARY\",\"value\":\"a\"}]," + Body),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[{\"name\":\"X-Canary\",\"value\":\"a\\u0000XMATPREVIEWCANARY\"}]," + Body),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[{\"name\":\"X-Canary\",\"value\":\"a\",\"value\":\"b\"}]," + Body),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body + ",\"sequence\":\"3-1\""),
                    "{\"candidate\":{\"parsed\":{\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body + "},\"raw\":{}}," + Route + "}",
                    "{\"candidate\":{\"raw\":{\"targetOrigin\":\"ftp://127.0.0.1\",\"requestBase64\":\"\"}}," + Route + "}",
                    "{\"candidate\":{\"raw\":{\"targetOrigin\":\"http://127.0.0.1:9\",\"requestBase64\":\"\",\"fixContentLength\":\"yes\"}}," + Route + "}",
                    "{\"projectedRecord\":{\"resultId\":\"XMATPREVIEWCANARY\",\"rowOffset\":0,\"expectedSourceId\":\"" + Guid.NewGuid() +
                        "\",\"expectedSnapshotId\":\"" + Guid.NewGuid() + "\"}," + Route + "}",
                    "{\"projectedRecord\":{\"resultId\":\"" + Guid.NewGuid() + "\",\"rowOffset\":1.5,\"expectedSourceId\":\"" +
                        Guid.NewGuid() + "\",\"expectedSnapshotId\":\"" + Guid.NewGuid() + "\"}," + Route + "}",
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"options\":{\"repeat\":\"2\"}," + Route),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"options\":{\"repeat\":4294967296}," + Route),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"options\":{\"verify\":1}," + Route),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"options\":{\"httpVersion\":\"3\"}," + Route),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"route\":{\"kind\":\"socks\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"route\":{\"kind\":\"direct\",\"connectTo\":\"127.0.0.1:443\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"route\":{\"kind\":\"connectTo\",\"connectTo\":\"previewcanary.example:443\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"route\":{\"kind\":\"explicitProxy\",\"proxy\":\"https://previewcanary.example\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route,
                        "\"route\":{\"kind\":\"managed\",\"managedCapture\":{\"sourceId\":\"00000000-0000-0000-0000-000000000000\",\"captureId\":\"" + Guid.NewGuid() + "\"}}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"route\":{\"kind\":\"direct\"},\"route\":{\"kind\":\"managed\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[],\"body\":{\"encoding\":\"utf8\",\"value\":\"\",\"path\":\"C:\\\\XMATPREVIEWCANARY.bin\"}"),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"options\":{\"allowUnsafeMethods\":true}," + Route),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route, "\"options\":{\"baseline\":\"XMATPREVIEWCANARY\"}," + Route),
                    Parsed("\"method\":\"GET\"," + Url + ",\"headers\":[]," + Body).Replace(Route,
                        "\"route\":{\"kind\":\"direct\",\"clientCertificateThumbprint\":\"XMATPREVIEWCANARY\"}"),
                    // Base64 with a whole group of whitespace, which decoding skips, leaving fewer bytes than its length gives.
                    Parsed("\"method\":\"POST\"," + Url + ",\"headers\":[],\"body\":{\"encoding\":\"base64\",\"value\":\"AAAA    \"}"),
                    "{\"candidate\":{\"raw\":{\"targetOrigin\":\"http://127.0.0.1:9\",\"requestBase64\":\"" +
                        Convert.ToBase64String(Encoding.ASCII.GetBytes("GET /ab HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n")) + "    \"}}," +
                        Route + "}",
                };
                for (var index = 0; index < malformed.Length; index++)
                {
                    AssertPreviewError(
                        PreviewCall(client, JsonDocument.Parse(malformed[index]).RootElement.Clone(), "malformed-" + index), "InvalidRequest");
                }
                AssertPreviewError(ReplyTo(client, PreviewTool, new(), new RequestId("missing")), "InvalidRequest");

                // Each bound, exactly: what is within it is previewed, and what passes it is refused, never cut.
                var url = "http://127.0.0.1:9/";
                const int Bound = AgentDataApplication.MaximumPreviewBodyBytes;
                object Direct(object candidate) => new { candidate, route = new { kind = "direct" } };
                long Within(object candidate)
                {
                    var content = PreviewContent(client, Direct(candidate), "within");
                    Assert.Equal("previewed", content.GetProperty("state").GetString());
                    return content.GetProperty("body").GetProperty("bytes").GetInt64();
                }
                void Beyond(object candidate) => AssertPreviewError(PreviewCall(client, Direct(candidate), "beyond"), "LimitExceeded");
                Assert.Equal(Bound, Within(ParsedCandidate("POST", url, body: new string('a', Bound))));
                Beyond(ParsedCandidate("POST", url, body: new string('a', Bound + 1)));
                var wide = new string('\u96ea', Bound / 3) + new string('a', Bound % 3);
                Assert.Equal(Bound, Within(ParsedCandidate("POST", url, body: wide)));
                Beyond(ParsedCandidate("POST", url, body: wide + "a"));
                Assert.Equal(Bound, Within(ParsedCandidate("POST", url, encoding: "base64", body: Convert.ToBase64String(new byte[Bound]))));
                Beyond(ParsedCandidate("POST", url, encoding: "base64", body: Convert.ToBase64String(new byte[Bound + 1])));
                Beyond(ParsedCandidate(new string('A', 65), url));
                Beyond(ParsedCandidate("GET", url + new string('u', 64 * 1024)));
                Beyond(ParsedCandidate("GET", url, Enumerable.Range(0, 257).Select(index => (object)new { name = "X-H" + index, value = "v" }).ToArray()));
                Beyond(ParsedCandidate("GET", url, [new { name = "X", value = new string('h', Bound) }]));
                Assert.Equal(1, Within(ParsedCandidate("POST", url, Enumerable.Range(0, 256).Select(index => (object)new { name = "X-H" + index, value = "v" }).ToArray(), body: "b")));

                // Literal text is never an include directive: a body that names a file is only that text.
                const string Include = "@C:\\XMATPREVIEWCANARY\\body.bin";
                Assert.Equal(Include.Length, Within(ParsedCandidate("POST", url, body: Include)));

                // Bounded as sent: it fits only once Content-Length is fixed; unfixed, the bytes are refused for framing.
                const string Head = "POST / HTTP/1.1\r\nHost: 127.0.0.1:9\r\nContent-Length: ";
                var exact = AgentDataApplication.MaximumPreviewRequestBytes - Head.Length - 4 - 6;
                string RawText(int body, string length) => Head + length + "\r\n\r\n" + new string('r', body);
                Assert.Equal(exact, Within(RawCandidate("http://127.0.0.1:9", RawText(exact, exact.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
                Assert.Equal(AgentDataApplication.MaximumPreviewRequestBytes, RawText(exact, exact.ToString(System.Globalization.CultureInfo.InvariantCulture)).Length);
                var growing = RawText(exact + 1, "0");
                Assert.True(growing.Length <= AgentDataApplication.MaximumPreviewRequestBytes);
                Beyond(RawCandidate("http://127.0.0.1:9", growing, fixContentLength: true));
                var framing = PreviewContent(client, Direct(RawCandidate("http://127.0.0.1:9", growing)), "framing");
                Assert.Equal(("invalid", RawCodes.Framing), (framing.GetProperty("state").GetString(), framing.GetProperty("code").GetString()));
                Beyond(RawCandidate("http://127.0.0.1:9", RawText(AgentDataApplication.MaximumPreviewRequestBytes, "1")));
            });
        }

        // An owned Web Proxy record holds no request in any view or action level: only insufficientProjectedData, checked
        // references and route consents. Another connection's, a released or a replay summary's result has no such record.
        [Theory]
        [InlineData(false, false, true)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public void ProjectedRecordsAreOnlyEverInsufficient(bool headless, bool fullControl, bool complete)
        {
            WithPreviewHost(headless, fullControl, complete, fixture =>
            {
                var client = fixture.Client;
                var resultId = RunData(client, fixture.Host, fixture.Owner, fixture.Source, "WebProxy", false, "projected");
                var page = DataPage(client, resultId);
                var snapshotId = page.GetProperty("snapshotId").GetGuid();
                Assert.Equal(JsonValueKind.Null, page.GetProperty("captureEpoch").ValueKind);
                object Request(Guid result, int row, Guid? source = null, Guid? snapshot = null, long? epoch = null, object options = null) => new
                {
                    projectedRecord = new
                    {
                        resultId = result,
                        rowOffset = row,
                        expectedSourceId = source ?? fixture.Source,
                        expectedSnapshotId = snapshot ?? snapshotId,
                        expectedCaptureEpoch = epoch,
                    },
                    options = options ?? new { verify = true, unconditional = true },
                    route = new { kind = "connectTo", connectTo = PreviewCanaryAddress + ":443", windowsAuthConfigured = true },
                };

                var insufficient = PreviewContent(client, Request(resultId, 0));
                Assert.Equal("insufficientProjectedData", insufficient.GetProperty("state").GetString());
                foreach (var unknown in new[] { "code", "sends", "sequence", "unsafeMethod" })
                    Assert.Equal(JsonValueKind.Null, insufficient.GetProperty(unknown).ValueKind);
                Assert.Equal("unknown", insufficient.GetProperty("originChange").GetString());
                Assert.Equal(new[] { "connectTo", "windowsAuth" }, Strings(insufficient, "requiredConsents"));
                Assert.Equal(new[] { "requestValidity", "unsafeMethod", "originChange", "transport" }, Strings(insufficient, "undeterminedChecks"));
                Assert.Equal(("1.1", 0, 30, 16L * 1024 * 1024),
                    (insufficient.GetProperty("httpVersion").GetString(), insufficient.GetProperty("maxRedirects").GetInt32(),
                        insufficient.GetProperty("timeoutSeconds").GetInt32(), insufficient.GetProperty("responseLimitBytes").GetInt64()));
                Assert.Equal("{\"requested\":true,\"baseline\":\"unknown\"}", insufficient.GetProperty("verification").GetRawText());
                Assert.Equal("{\"encoding\":\"unknown\",\"bytes\":null,\"complete\":false}", insufficient.GetProperty("body").GetRawText());
                var binding = insufficient.GetProperty("binding");
                Assert.Equal(("projectedRecord", resultId, 0, fixture.Source, snapshotId),
                    (binding.GetProperty("kind").GetString(), binding.GetProperty("resultId").GetGuid(), binding.GetProperty("rowOffset").GetInt32(),
                        binding.GetProperty("sourceId").GetGuid(), binding.GetProperty("snapshotId").GetGuid()));
                Assert.Equal("credentials=deferred", Checks(insufficient)[2]);
                Assert.DoesNotContain(PreviewCanaryAddress, insufficient.GetRawText(), StringComparison.Ordinal);
                var invalid = PreviewContent(client, Request(resultId, 0, options: new { repeat = 0 }));
                Assert.Equal(("invalid", "replay.options.invalid"),
                    (invalid.GetProperty("state").GetString(), invalid.GetProperty("code").GetString()));

                AssertPreviewError(PreviewCall(client, Request(resultId, 0, epoch: 1)), "SourceChanged");
                AssertPreviewError(PreviewCall(client, Request(resultId, 0, source: Guid.NewGuid())), "SourceChanged");
                AssertPreviewError(PreviewCall(client, Request(resultId, 0, snapshot: Guid.NewGuid())), "SourceChanged");
                AssertPreviewError(PreviewCall(client, Request(resultId, 1)), "OperationNotFound");
                AssertPreviewError(PreviewCall(client, Request(resultId, -1)), "OperationNotFound");
                Assert.False(fixture.Host.HasReplyClassification(fixture.Owner));

                var other = Complete(Connect(fixture.Host, "replay preview borrower"));
                try
                {
                    AssertPreviewError(PreviewCall(other, Request(resultId, 0)), "OperationNotFound");
                }
                finally
                {
                    Finish(other.DisposeAsync().AsTask());
                }

                var summary = OpenSummary(client, fixture.Host, fixture.Owner, WriteReplaySummary(fixture.Directory, "summary.json", 2), "projected-summary");
                AssertPreviewError(PreviewCall(client, Request(summary, 0)), "OperationNotFound");
                Assert.False(SummaryCall(client, "xmat_release_data_result", new() { ["resultId"] = resultId }).IsError ?? false);
                AssertPreviewError(PreviewCall(client, Request(resultId, 0)), "OperationNotFound");
            });
        }

        // Observed on this host's own capture by its catalog ID: its run, a stale run or why there is none. Send-only
        // checks, the self-loop among them, stay deferred, and nothing is acquired or opened.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ManagedRoutesAreObservedButNeverAcquired(bool headless)
        {
            WithPreviewHost(headless, true, true, fixture =>
            {
                var client = fixture.Client;
                var controller = fixture.Capture.Controller;
                var route = PublishRoute(controller);
                var unseen = new Context("unseen capture");
                fixture.Model.CaptureDeviceContexts.Add(unseen);
                try
                {
                    var capture = fixture.Model.CaptureCatalog.DescribeTarget(fixture.Capture);
                    object Managed(Guid captureId, string url = "http://127.0.0.1:8081/", Guid? source = null, long? revision = null,
                        Guid? run = null) => new
                        {
                            candidate = ParsedCandidate("GET", url),
                            route = new
                            {
                                kind = "managed",
                                managedCapture = new { sourceId = source ?? fixture.Source, captureId, expectedCaptureRevision = revision, expectedRunId = run },
                            },
                        };

                    var available = PreviewContent(client, Managed(capture.Id, revision: capture.Revision, run: route.RunId));
                    Assert.Equal("previewed", available.GetProperty("state").GetString());
                    Assert.Equal(new[] { "managedProxy" }, Strings(available, "requiredConsents"));
                    var observation = available.GetProperty("route").GetProperty("observation");
                    Assert.Equal(
                        (capture.Id, capture.Revision, capture.CaptureEpoch, route.RunId, "available"),
                        (observation.GetProperty("captureId").GetGuid(), observation.GetProperty("captureRevision").GetInt64(),
                            observation.GetProperty("captureEpoch").GetInt64(), observation.GetProperty("observedRunId").GetGuid(),
                            observation.GetProperty("availability").GetString()));
                    Assert.Equal(new[] { "routeBinding=deferred", "selfLoop=deferred" }, Checks(available).Take(2));

                    // The listener itself is a request that a send would refuse; a preview never claims that it passes.
                    var looping = PreviewContent(client, Managed(capture.Id, "http://127.0.0.1:8080/"));
                    Assert.Equal(("previewed", "selfLoop=deferred"), (looping.GetProperty("state").GetString(), Checks(looping)[1]));

                    var stale = PreviewContent(client, Managed(capture.Id, run: Guid.NewGuid())).GetProperty("route").GetProperty("observation");
                    Assert.Equal(("staleRun", route.RunId), (stale.GetProperty("availability").GetString(), stale.GetProperty("observedRunId").GetGuid()));

                    AssertPreviewError(PreviewCall(client, Managed(controller.SourceStamp.SourceId)), "OperationNotFound");
                    AssertPreviewError(PreviewCall(client, Managed(capture.Id, source: Guid.NewGuid())), "SourceChanged");
                    AssertPreviewError(PreviewCall(client, Managed(capture.Id, revision: capture.Revision + 1)), "SourceChanged");

                    var scoped = PreviewContent(client, Managed(capture.Id, "https://127.0.0.1:8081/"));
                    Assert.Equal(("invalid", ReplayOperation.ManagedRouteScopeCode, "available"),
                        (scoped.GetProperty("state").GetString(), scoped.GetProperty("code").GetString(),
                            scoped.GetProperty("route").GetProperty("observation").GetProperty("availability").GetString()));
                    var raw = PreviewContent(client, new
                    {
                        candidate = RawCandidate("http://127.0.0.1:8081", "GET / HTTP/1.1\r\nHost: 127.0.0.1:8081\r\n\r\n"),
                        route = new { kind = "managed", managedCapture = new { sourceId = fixture.Source, captureId = capture.Id } },
                    });
                    Assert.Equal(ReplayOperation.ManagedRouteUnsupportedCode, raw.GetProperty("code").GetString());

                    var hidden = PreviewContent(client, Managed(fixture.Model.CaptureCatalog.DescribeTarget(unseen).Id));
                    Assert.Equal("unobservable", hidden.GetProperty("route").GetProperty("observation").GetProperty("availability").GetString());
                    Assert.Equal(new[] { "routeBinding=unobservable", "selfLoop=unobservable" }, Checks(hidden).Take(2));

                    controller.IsRunning = false;
                    var stopped = PreviewContent(client, Managed(capture.Id)).GetProperty("route").GetProperty("observation");
                    Assert.Equal("unavailable", stopped.GetProperty("availability").GetString());
                    Assert.Equal(JsonValueKind.Null, stopped.GetProperty("observedRunId").ValueKind);

                    Assert.Equal(0, RouteLeases(route));
                    Assert.True(route.IsCurrent);
                    Assert.False(fixture.Host.HasReplyClassification(fixture.Owner));

                    // Running again, no route reaching its listener: its metadata says so, and nothing is bound or started.
                    route.Invalidate();
                    controller.IsRunning = true;
                    using (Replay.ManagedReplayRouteObserverTests.ListenOn(controller, System.Net.IPAddress.Parse("192.0.2.10")))
                    {
                        var bound = PreviewContent(client, Managed(capture.Id));
                        var listener = bound.GetProperty("route").GetProperty("observation");
                        Assert.Equal(
                            ("previewed", "ineligibleListener", JsonValueKind.Null),
                            (bound.GetProperty("state").GetString(), listener.GetProperty("availability").GetString(),
                                listener.GetProperty("observedRunId").ValueKind));
                        Assert.Equal(new[] { "routeBinding=deferred", "selfLoop=deferred" }, Checks(bound).Take(2));
                    }
                }
                finally
                {
                    route.Invalidate();
                    controller.IsRunning = false;
                }
            });
        }

        // Capture, record and session are checked again after observing, and the route before replying: a restart, release
        // or sharing change meanwhile is a fixed error, and a revocation leaves no description at all.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WhatChangesWhileARouteIsObservedIsNeverDescribedAsItWas(bool headless)
        {
            HeldRouteObserver held = null;
            WithPreviewHost(headless, true, true, fixture =>
            {
                var client = fixture.Client;
                var controller = fixture.Capture.Controller;
                // Searched while the capture is stopped, as a search of the active source needs.
                var resultId = RunData(client, fixture.Host, fixture.Owner, fixture.Source, "WebProxy", false, "observed");
                var snapshotId = DataPage(client, resultId).GetProperty("snapshotId").GetGuid();
                var route = PublishRoute(controller);
                try
                {
                    var captureId = fixture.Model.CaptureCatalog.DescribeTarget(fixture.Capture).Id;
                    var managed = new { kind = "managed", managedCapture = new { sourceId = fixture.Source, captureId } };
                    var supplied = new Dictionary<string, JsonElement>
                    {
                        ["request"] = Json(new { candidate = ParsedCandidate("GET", "http://127.0.0.1:8081/"), route = managed }),
                    };
                    var projected = new Dictionary<string, JsonElement>
                    {
                        ["request"] = Json(new
                        {
                            projectedRecord = new { resultId, rowOffset = 0, expectedSourceId = fixture.Source, expectedSnapshotId = snapshotId },
                            route = managed,
                        }),
                    };

                    var second = held.Hold(held.Calls + 2);
                    var restarted = ToolRequest(client, PreviewTool, supplied, new RequestId("restarted"));
                    Finish(second.Entered);
                    route.Invalidate();
                    controller.IsRunning = false;
                    route = PublishRoute(controller);
                    second.Open();
                    AssertPreviewError(ToolResult(Complete(restarted)), "SourceChanged");

                    var first = held.Hold(held.Calls + 1);
                    var released = ToolRequest(client, PreviewTool, projected, new RequestId("released"));
                    Finish(first.Entered);
                    Assert.False(SummaryCall(client, "xmat_release_data_result", new() { ["resultId"] = resultId }).IsError ?? false);
                    first.Open();
                    AssertPreviewError(ToolResult(Complete(released)), "OperationNotFound");

                    first = held.Hold(held.Calls + 1);
                    var redacted = ToolRequest(client, PreviewTool, supplied, new RequestId("redacted"));
                    Finish(first.Entered);
                    Complete(fixture.Policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = AgentActionAccess.FullControl,
                        DataSharing = AgentDataSharing.Redacted,
                    }, fixture.Policy.Current.Settings.Revision));
                    Finish(fixture.Host.SynchronizePolicyAsync());
                    first.Open();
                    AssertPreviewError(ToolResult(Complete(redacted)), "SourceChanged");
                    Assert.Equal(0, RouteLeases(route));

                    // Revoked: session then connection end; the held call gets SessionClosed, or nothing after the close.
                    first = held.Hold(held.Calls + 1);
                    var revoked = ToolRequest(client, PreviewTool, supplied, new RequestId("revoked"));
                    Finish(first.Entered);
                    var revoking = Task.Run(() => fixture.Host.RevokeAsync(fixture.Owner.Id));
                    CaptureDeviceTestData.PumpUntil(() => !Connected(fixture.Host, fixture.Owner));
                    first.Open();
                    CaptureDeviceTestData.PumpUntil(() => revoked.IsCompleted);
                    if (revoked.IsCompletedSuccessfully)
                        AssertPreviewError(ToolResult(Complete(revoked)), "SessionClosed");
                    else
                        _ = revoked.Exception;
                    Finish(revoking);
                    CaptureDeviceTestData.PumpUntil(() => !Serves(fixture.Host, fixture.Owner));
                    Assert.Equal(0, RouteLeases(route));
                    Assert.False(fixture.Host.HasReplyClassification(fixture.Owner));
                }
                finally
                {
                    held.OpenAll();
                    route.Invalidate();
                    controller.IsRunning = false;
                }
            }, observer: inner => held = new HeldRouteObserver(inner));
        }

        // At the shorter of 60 s and the query timeout (host clock), a held observation gets QueryTimeout; the next works.
        [Theory]
        [InlineData(false, 30)]
        [InlineData(true, 120)]
        public void PreviewDeadlinesAreTheShorterOf60SecondsAndTheSessionsTimeout(bool headless, int sessionSeconds)
        {
            var clock = new ManualClock();
            HeldRouteObserver held = null;
            var deadline = TimeSpan.FromSeconds(Math.Min(60, sessionSeconds));
            var second = TimeSpan.FromSeconds(1);
            WithPreviewHost(headless, true, true, fixture =>
            {
                var controller = fixture.Capture.Controller;
                var route = PublishRoute(controller);
                try
                {
                    var captureId = fixture.Model.CaptureCatalog.DescribeTarget(fixture.Capture).Id;
                    var request = new Dictionary<string, JsonElement>
                    {
                        ["request"] = Json(new
                        {
                            candidate = ParsedCandidate("GET", "http://127.0.0.1:8081/"),
                            route = new { kind = "managed", managedCapture = new { sourceId = fixture.Source, captureId } },
                        }),
                    };
                    var gate = held.Hold(held.Calls + 1);
                    var pending = ToolRequest(fixture.Client, PreviewTool, request, new RequestId("deadline"));
                    Finish(gate.Entered);
                    clock.Advance(deadline - second);
                    Settle();
                    Assert.False(pending.IsCompleted);
                    clock.Advance(second);
                    AssertPreviewError(ToolResult(Complete(pending)), "QueryTimeout");
                    gate.Open();
                    Assert.False(ToolResult(Complete(ToolRequest(fixture.Client, PreviewTool, request, new RequestId("after")))).IsError ?? false);
                }
                finally
                {
                    held.OpenAll();
                    route.Invalidate();
                    controller.IsRunning = false;
                }
            }, limits: new AgentLimits(queryTimeoutSeconds: sessionSeconds), clock: clock,
                observer: inner => held = new HeldRouteObserver(inner));
        }

        // Replies are bounded as written, with the request's own ID: only LimitExceeded when the ID leaves room for nothing
        // else, and when not even that fits, nothing is sent and the connection ends.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PreviewRepliesAreBoundedAsTheTransportWritesThem(bool headless)
        {
            WithPreviewHost(headless, true, true, fixture =>
            {
                var client = fixture.Client;
                var ceiling = AgentReplyLimit.Ceiling(fixture.Host.Runtime.GetSession(fixture.Owner).Limits.ResponseBytes);
                var request = new Dictionary<string, JsonElement>
                {
                    ["request"] = Json(new { candidate = ParsedCandidate("GET", "http://127.0.0.1:9/"), route = new { kind = "direct" } }),
                };
                var sent = Complete(ToolRequest(client, PreviewTool, request, new RequestId("small")));
                Assert.True(WrittenBytes(sent) <= ceiling);
                Assert.Equal("previewed", Payload(ToolResult(sent)).GetProperty("state").GetString());
                foreach (var edge in new[] { EdgeId(fixture.Host, fixture.Owner), EdgeId(fixture.Host, fixture.Owner, '\u96ea') })
                {
                    Assert.True(AnsweredWithin(client, PreviewTool, request, edge, ceiling));
                    Assert.True(AnsweredWithin(client, PreviewTool, new() { ["request"] = Json("XMATPREVIEWCANARY") }, edge, ceiling));
                    Assert.True(AnsweredWithin(client, PreviewTool, new(), edge, ceiling));
                }
                var longId = new RequestId(new string('i', ceiling - 600));
                AssertPreviewError(ReplyTo(client, PreviewTool, request, longId), "LimitExceeded");

                var unanswerable = ToolRequest(client, PreviewTool, request, new RequestId(new string('c', ceiling)));
                CaptureDeviceTestData.PumpUntil(() => unanswerable.IsCompleted);
                Assert.True(unanswerable.IsFaulted || unanswerable.IsCanceled);
                _ = unanswerable.Exception;
                CaptureDeviceTestData.PumpUntil(() => !Serves(fixture.Host, fixture.Owner));
                Assert.Empty(fixture.Host.Runtime.GetOwnedResources());
            });
        }

        // A session whose reply bound cannot carry a preview gets only the fixed LimitExceeded, within that bound.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void APreviewThatASmallReplyBoundCannotCarryIsRefusedWithinIt(bool headless)
        {
            const int Bound = 1024;
            WithPreviewHost(headless, true, true, fixture =>
            {
                var sent = Complete(ToolRequest(fixture.Client, PreviewTool, new()
                {
                    ["request"] = Json(new { candidate = ParsedCandidate("GET", "http://127.0.0.1:9/"), route = new { kind = "direct" } }),
                }, new RequestId("small-bound")));
                Assert.True(WrittenBytes(sent) <= Bound);
                AssertPreviewError(ToolResult(sent), "LimitExceeded");
            }, limits: new AgentLimits(responseBytes: Bound));
        }

        // A policy host with a stopped Web Proxy capture of the active source. Under its own limits, a session's general
        // replies may not fit, so only preview calls are made.
        private void WithPreviewHost(
            bool headless, bool fullControl, bool complete, Action<PreviewFixture> action, AgentLimits limits = null,
            TimeProvider clock = null, Func<IManagedReplayRouteObserver, IManagedReplayRouteObserver> observer = null)
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1, host: "127.0.0.1");
                var model = new CaptureAppModel { ActiveDatabase = database };
                var capture = new ScriptCaptureContext("preview capture");
                model.CaptureDeviceContexts.Add(capture);
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                model.ConfigureAgentPolicy(policy, headless);
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher, policy: policy, initialLimits: limits,
                    timeProvider: clock,
                    routeObserver: observer?.Invoke(new ManagedReplayRouteObserver(model, Dispatcher.CurrentDispatcher)));
                McpClient client = null;
                try
                {
                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = fullControl ? AgentActionAccess.FullControl : AgentActionAccess.InspectAndExport,
                        DataSharing = complete ? AgentDataSharing.Complete : AgentDataSharing.Redacted,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host, "replay preview"));
                    var owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    Assert.Equal(limits ?? new AgentLimits(), host.Runtime.GetSession(owner).Limits);
                    if (limits == null)
                    {
                        var info = Payload(Complete(client.CallToolAsync("xmat_get_session").AsTask()));
                        Assert.Equal(headless ? "headless" : "desktop", info.GetProperty("hostMode").GetString());
                    }
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    action(new PreviewFixture(host, owner, client, model, capture, policy, source, directory.Root));
                }
                finally
                {
                    capture.Controller.IsRunning = false;
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                }
            });
        }

        private static object ParsedCandidate(
            string method, string url, object[] headers = null, string encoding = "utf8", string body = "", string sequence = null) =>
            new { parsed = new { method, url, headers = headers ?? Array.Empty<object>(), body = new { encoding, value = body }, sequence } };

        private static object RawCandidate(string target, string request, bool fixContentLength = false) => new
        {
            raw = new
            {
                targetOrigin = target,
                requestBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes(request)),
                fixContentLength,
            },
        };

        private static CallToolResult PreviewCall(McpClient client, object request, string id = "preview") =>
            ReplyTo(client, PreviewTool, new() { ["request"] = request is JsonElement given ? given : Json(request) }, new RequestId(id));

        // A reply that is not an error: exactly the closed set of members, its text the same, and no canary.
        private static JsonElement PreviewContent(McpClient client, object request, string id = "preview")
        {
            var reply = PreviewCall(client, request, id);
            var content = Payload(reply);
            Assert.False(reply.IsError ?? false, content.GetRawText());
            Assert.Equal(PreviewMembers, content.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
            Assert.Equal(content.GetRawText(), Assert.Single(reply.Content.OfType<TextContentBlock>()).Text);
            Assert.DoesNotContain(PreviewCanary, content.GetRawText(), StringComparison.OrdinalIgnoreCase);
            return content;
        }

        // A reply that is only this fixed error, in its structured content and text, with no canary.
        private static void AssertPreviewError(CallToolResult reply, string error)
        {
            Assert.True(reply.IsError);
            var content = Payload(reply);
            Assert.Equal(error, content.GetProperty("error").GetString());
            Assert.Empty(content.EnumerateObject().Select(member => member.Name).Except(new[] { "dataSharing", "error" }));
            var text = Assert.Single(reply.Content.OfType<TextContentBlock>()).Text;
            Assert.True(text == content.GetRawText() || text == error, text);
            Assert.DoesNotContain(PreviewCanary, content.GetRawText() + text, StringComparison.OrdinalIgnoreCase);
        }

        private static string[] Strings(JsonElement content, string name) =>
            content.GetProperty(name).EnumerateArray().Select(item => item.GetString()).ToArray();

        // Each execution check as kind=state, in the reply's order.
        private static string[] Checks(JsonElement content) =>
            content.GetProperty("executionChecks").EnumerateArray()
                .Select(check => check.GetProperty("kind").GetString() + "=" + check.GetProperty("state").GetString()).ToArray();

        // Publishes a route of a new run on the controller as a start does and marks it running; it opens nothing.
        private static ManagedReplayRouteState PublishRoute(WebServiceDeviceCaptureController controller)
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            var route = new ManagedReplayRouteState(
                controller.SourceStamp.SourceId,
                Guid.NewGuid(),
                proxy,
                (_, _, _) => throw new InvalidOperationException("A preview opened a managed connection."));
            typeof(WebServiceDeviceCaptureController)
                .GetField("_managedReplayRoute", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(controller, route);
            controller.IsRunning = true;
            return route;
        }

        // The leases that the route has given and not had back.
        private static int RouteLeases(ManagedReplayRouteState route) =>
            (int)typeof(ManagedReplayRouteState).GetField("_leases", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(route);

        // A session that the runtime no longer knows is not connected.
        private static bool Connected(AgentAccessHost host, AgentSession session)
        {
            try
            { return host.Runtime.GetSession(session).State == AgentSessionState.Connected; }
            catch (AgentAccessException)
            { return false; }
        }

        private sealed record PreviewFixture(
            AgentAccessHost Host, AgentSession Owner, McpClient Client, CaptureAppModel Model, ScriptCaptureContext Capture,
            AgentAccessPolicyService Policy, Guid Source, string Directory);

        // Wraps the production observer; observation N can be held at its own gate until it opens or its token ends.
        private sealed class HeldRouteObserver(IManagedReplayRouteObserver inner) : IManagedReplayRouteObserver
        {
            private readonly Dictionary<int, Gate> _gates = new();
            private int _calls;

            internal int Calls => Volatile.Read(ref _calls);

            internal Gate Hold(int call)
            {
                var gate = new Gate();
                gate.Close();
                lock (_gates)
                    _gates[call] = gate;
                return gate;
            }

            // For a test that failed while an observation was held.
            internal void OpenAll()
            {
                lock (_gates)
                {
                    foreach (var gate in _gates.Values)
                        gate.Open();
                }
            }

            public async Task<ManagedReplayRouteObservation> ObserveAsync(
                ManagedReplayRouteQuery query, CancellationToken cancellationToken)
            {
                Gate gate;
                lock (_gates)
                    _gates.TryGetValue(Interlocked.Increment(ref _calls), out gate);
                if (gate != null)
                    await gate.PassAsync(cancellationToken);
                return await inner.ObserveAsync(query, cancellationToken);
            }
        }
    }
}
