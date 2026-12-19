// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Analysis;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using static XMAT.Tests.Operations.Export.ExportTestData;

namespace XMAT.Tests.Operations.Captures
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class HarCaptureInputTests
    {
        private const int Mib = 1024 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        public static TheoryData<int[]> LoneSurrogateCodeUnits => new()
        {
            new[] { 0xD800 },
            new[] { 0xDC00 },
            new[] { 0xD800, 0xD800, 0xDC00 },
            new[] { 0xDC00, 0xD800 },
        };

        public static TheoryData<string, int[]> UnsafeHeadValues => new()
        {
            { "method", new[] { (int)'G', (int)'E', (int)'T', 0x000D, (int)'X' } },
            { "url", new[] { (int)'h', (int)'t', (int)'t', (int)'p', (int)':', (int)'/', (int)'/', 0x001F } },
            { "url", new[] { (int)'h', (int)'t', (int)'t', (int)'p', (int)':', (int)'/', (int)'/', 0x007F } },
            { "requestVersion", new[] { (int)'H', (int)'T', (int)'T', (int)'P', (int)'/', (int)'1', 0x0000 } },
            { "requestVersion", new[] { (int)'H', (int)'T', (int)'T', (int)'P', (int)'/', (int)'1', 0x007F } },
            { "requestHeaderName", new[] { (int)'X', 0x000A, (int)'Y' } },
            { "requestHeaderValue", new[] { (int)'a', 0x000D, 0x000A, (int)'X', (int)':', (int)'y' } },
            { "responseVersion", new[] { (int)'H', (int)'T', (int)'T', (int)'P', (int)'/', (int)'2', 0x0000 } },
            { "statusText", new[] { (int)'O', (int)'K', 0x000A, (int)'X' } },
            { "statusText", new[] { (int)'O', (int)'K', 0x0001 } },
            { "statusText", new[] { (int)'O', (int)'K', 0x007F } },
            { "responseHeaderName", new[] { (int)'X', 0x000D, (int)'Y' } },
            { "responseHeaderValue", new[] { (int)'a', 0x0000, (int)'b' } },
        };

        [Fact]
        public void Read_MapsHarClaimsAndAvailabilityWithoutInventingWireFidelity()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonObject request = entry["request"].AsObject();
            request["headers"] = SyntheticHar.Headers(
                ("Host", "example.test"),
                ("X-Repeat", "first"),
                ("X-Repeat", "second"),
                ("Content-Type", "text/plain; charset=iso-8859-1"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain; charset=iso-8859-1",
                ["text"] = "caf\u00e9",
            };
            request["bodySize"] = 4;
            JsonObject response = entry["response"].AsObject();
            response["headers"] = SyntheticHar.Headers(
                ("Content-Type", "application/octet-stream"),
                ("Content-Encoding", "gzip"),
                ("Content-Length", "3"),
                ("X-Repeat", "first"),
                ("X-Repeat", "second"));
            response["content"] = new JsonObject
            {
                ["size"] = 3,
                ["mimeType"] = "application/octet-stream",
                ["text"] = Convert.ToBase64String(new byte[] { 0, 1, 2 }),
                ["encoding"] = "base64",
            };
            entry["pageref"] = "page-secret";
            JsonObject document = SyntheticHar.Document(entry);
            document["log"].AsObject()["pages"] = new JsonArray(new JsonObject
            {
                ["startedDateTime"] = SyntheticHar.Started,
                ["id"] = "page-secret",
                ["title"] = "page-title-secret",
                ["pageTimings"] = new JsonObject(),
            });
            string path = SyntheticHar.Write(directory.Root, "capture.bin", document);
            var diagnostics = new List<OperationDiagnostic>();

            using LoadedInput loaded = new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                AnalysisLimits.Default,
                diagnostics,
                CancellationToken.None);

            Assert.Equal("Har", loaded.Kind.ToString());
            Assert.Matches("^[0-9a-f]{64}$", loaded.InputSha256);
            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.Equal(
                ("https", "example.test", "443", "/path?first=1&first=2", "GET", "200"),
                (
                    record.Str(WebServiceCaptureMethod.FieldKey_RequestScheme),
                    record.Str(WebServiceCaptureMethod.FieldKey_RequestHost),
                    record.Str(WebServiceCaptureMethod.FieldKey_RequestPort),
                    record.Str(WebServiceCaptureMethod.FieldKey_RequestPath),
                    record.Str(WebServiceCaptureMethod.FieldKey_RequestMethod),
                    record.Str(WebServiceCaptureMethod.FieldKey_RequestStatus)));
            string requestHead = record.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
            Assert.StartsWith(
                "GET https://example.test/path?first=1&first=2 HTTP/1.1\r\n",
                requestHead,
                StringComparison.Ordinal);
            Assert.True(
                requestHead.IndexOf("X-Repeat: first", StringComparison.Ordinal) <
                requestHead.IndexOf("X-Repeat: second", StringComparison.Ordinal));
            string responseHead = record.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders);
            Assert.DoesNotContain("Content-Encoding", responseHead, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Content-Length", responseHead, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                responseHead.IndexOf("X-Repeat: first", StringComparison.Ordinal) <
                responseHead.IndexOf("X-Repeat: second", StringComparison.Ordinal));
            Assert.Equal(
                Encoding.UTF8.GetBytes("caf\u00e9"),
                Body(record, WebServiceCaptureMethod.FieldKey_RequestBody));
            Assert.Equal(new byte[] { 0, 1, 2 }, Body(record, WebServiceCaptureMethod.FieldKey_ResponseBody));
            Assert.True(((IRawDataRecord)record).TryReadRaw("HeadersUninspectable", out object provenance));
            Assert.Equal(-1L, provenance);
            string metadata = record.Str("HarMetadata");
            Assert.Contains("\"schema\":\"xmat-har/1\"", metadata, StringComparison.Ordinal);
            Assert.Contains("synthesized-har-decoded", metadata, StringComparison.Ordinal);
            Assert.Contains("utf8-transcoded", metadata, StringComparison.Ordinal);
            Assert.Contains("base64-content", metadata, StringComparison.Ordinal);
            Assert.Contains("\"wireFraming\":\"unavailable\"", metadata, StringComparison.Ordinal);
            Assert.Contains("Content-Encoding", metadata, StringComparison.Ordinal);
            Assert.DoesNotContain("page-secret", metadata, StringComparison.Ordinal);
            Assert.DoesNotContain("page-title-secret", metadata, StringComparison.Ordinal);
            Assert.Equal(
                "analysis.input.har-pages-dropped",
                Assert.Single(diagnostics, item => item.Severity == OperationDiagnosticSeverity.Warning).Code);
        }

        [Theory]
        [InlineData("uninspectable", 1L)]
        [InlineData("unknown", -1L)]
        [InlineData("noKnownLoss", -1L)]
        public void Read_InterpretsQualifiedHeaderHistoryConservatively(string claim, long expected)
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["_xmat"] = new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["headerHistory"] = claim,
            };
            string path = SyntheticHar.Write(
                directory.Root,
                "header-history.har",
                SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.True(((IRawDataRecord)record).TryReadRaw(
                WebProxyCaptureSchema.HeadersUninspectable,
                out object stored));
            Assert.Equal(expected, stored);
        }

        [Fact]
        public void Read_TreatsInvalidQualifiedHeaderHistoryAsUninspectableAndIgnoresUnqualifiedClaim()
        {
            using var directory = new CliTestDirectory();
            JsonObject unrecognized = SyntheticHar.Entry();
            unrecognized["_xmat"] = new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["headerHistory"] = "bogus",
            };
            JsonObject wrongType = SyntheticHar.Entry();
            wrongType["_xmat"] = new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["headerHistory"] = 5,
            };
            JsonObject unqualified = SyntheticHar.Entry();
            unqualified["_xmat"] = new JsonObject
            {
                ["headerHistory"] = "uninspectable",
            };
            JsonObject foreignSchema = SyntheticHar.Entry();
            foreignSchema["_xmat"] = new JsonObject
            {
                ["schema"] = "other-har/1",
                ["headerHistory"] = "uninspectable",
            };
            string path = SyntheticHar.Write(
                directory.Root,
                "invalid-header-history.har",
                SyntheticHar.Document(unrecognized, wrongType, unqualified, foreignSchema));

            using LoadedInput loaded = Read(path);

            Assert.Equal(
                new long[] { 1, 1, -1, -1 },
                Assert.Single(loaded.Devices).Records.Select(record =>
                {
                    Assert.True(((IRawDataRecord)record).TryReadRaw(
                        WebProxyCaptureSchema.HeadersUninspectable,
                        out object stored));
                    return Assert.IsType<long>(stored);
                }));
        }

        [Fact]
        public void Read_IgnoresQualifiedResponseInterventionClaim()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["_xmat"] = new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["responseIntervention"] = "proxy-generated",
            };
            string path = SyntheticHar.Write(
                directory.Root,
                "response-intervention.har",
                SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.True(((IRawDataRecord)record).TryReadRaw(
                WebProxyCaptureSchema.ResponseInterventionField,
                out object stored));
            Assert.Equal(string.Empty, Assert.IsType<string>(stored));
            Assert.DoesNotContain(
                "responseIntervention",
                record.Str(WebProxyCaptureSchema.HarMetadata),
                StringComparison.Ordinal);
        }

        [Fact]
        public void Read_StatusZeroIsUnavailableResponseDataInsteadOfAnHttpStatusLine()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonObject response = entry["response"].AsObject();
            response["status"] = 0;
            response["statusText"] = string.Empty;
            response["headers"] = new JsonArray();
            response["content"] = new JsonObject
            {
                ["size"] = 0,
                ["mimeType"] = "x-unknown",
            };
            response["bodySize"] = -1;
            string path = SyntheticHar.Write(directory.Root, "status-zero.har", SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.Equal(string.Empty, record.Str(WebServiceCaptureMethod.FieldKey_RequestStatus));
            Assert.Equal(string.Empty, record.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp));
            Assert.Equal(string.Empty, record.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders));
            Assert.Empty(Body(record, WebServiceCaptureMethod.FieldKey_ResponseBody));
            Assert.Contains("status-zero", record.Str("HarMetadata"), StringComparison.Ordinal);
        }

        [Fact]
        public void Read_ZeroPlaceholderKeepsOnlyTheQualifiedElapsedClaim()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["time"] = 0;
            entry["timings"] = SyntheticHar.Timings(send: 0, wait: 0, receive: 0);
            entry["_xmat"] = ZeroPlaceholder(25);
            string path = SyntheticHar.Write(directory.Root, "placeholder.har", SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.Equal(string.Empty, record.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp));
            string metadata = record.Str("HarMetadata");
            Assert.Contains("\"elapsedMilliseconds\":25", metadata, StringComparison.Ordinal);
            Assert.Contains("zero-placeholder", metadata, StringComparison.Ordinal);
            Assert.DoesNotContain("\"timing\":\"har-total\"", metadata, StringComparison.Ordinal);
        }

        [Fact]
        public void Read_DistinguishesMissingEmptyAndParamsOnlyBodies()
        {
            using var directory = new CliTestDirectory();
            JsonObject missing = SyntheticHar.Entry();
            missing["request"].AsObject()["bodySize"] = -1;
            missing["response"].AsObject()["content"] = new JsonObject
            {
                ["size"] = 0,
                ["mimeType"] = "text/plain",
            };
            JsonObject empty = SyntheticHar.Entry();
            empty["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = string.Empty,
            };
            empty["response"].AsObject()["content"] = new JsonObject
            {
                ["size"] = 0,
                ["mimeType"] = "text/plain",
                ["text"] = string.Empty,
            };
            JsonObject parameters = SyntheticHar.Entry();
            parameters["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "application/x-www-form-urlencoded",
                ["params"] = SyntheticHar.NameValues(("secret", "value")),
            };
            JsonObject getEmpty = SyntheticHar.Entry();
            string path = SyntheticHar.Write(
                directory.Root,
                "availability.har",
                SyntheticHar.Document(missing, empty, parameters, getEmpty));

            using LoadedInput loaded = Read(path);

            JsonElement[] availability = Assert.Single(loaded.Devices).Records
                .Select(record =>
                {
                    using JsonDocument metadata = JsonDocument.Parse(record.Str("HarMetadata"));
                    return metadata.RootElement.GetProperty("availability").Clone();
                })
                .ToArray();
            Assert.Equal(
                "missing",
                availability[0].GetProperty("requestBody").GetProperty("reason").GetString());
            Assert.Equal(
                "missing",
                availability[0].GetProperty("responseBody").GetProperty("reason").GetString());
            Assert.Equal(0, availability[1].GetProperty("requestBody").GetProperty("byteLength").GetInt32());
            Assert.Equal(0, availability[1].GetProperty("responseBody").GetProperty("byteLength").GetInt32());
            Assert.Equal(
                "params-only",
                availability[2].GetProperty("requestBody").GetProperty("reason").GetString());
            Assert.Equal(0, availability[3].GetProperty("requestBody").GetProperty("byteLength").GetInt32());
            Assert.Empty(Body(Assert.Single(loaded.Devices).Records.ElementAt(2),
                WebServiceCaptureMethod.FieldKey_RequestBody));
        }

        [Fact]
        public void Read_TranscodedResponseTextUsesUtf8OperationalCharset()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonObject response = entry["response"].AsObject();
            response["headers"] = SyntheticHar.Headers(
                ("Content-Type", "text/plain; note=\"a;b\"; charset=iso-8859-1"));
            response["content"] = new JsonObject
            {
                ["size"] = 5,
                ["mimeType"] = "text/plain; note=\"a;b\"; charset=iso-8859-1",
                ["text"] = "caf\u00e9",
            };
            string path = SyntheticHar.Write(directory.Root, "transcoded.har", SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.Equal(Encoding.UTF8.GetBytes("caf\u00e9"),
                Body(record, WebServiceCaptureMethod.FieldKey_ResponseBody));
            Assert.Contains(
                "Content-Type: text/plain; note=\"a;b\"; charset=utf-8",
                record.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
                StringComparison.OrdinalIgnoreCase);
            string metadata = record.Str("HarMetadata");
            Assert.Contains("utf8-transcoded", metadata, StringComparison.Ordinal);
            using JsonDocument metadataDocument = JsonDocument.Parse(metadata);
            Assert.Equal(
                "text/plain; note=\"a;b\"; charset=iso-8859-1",
                metadataDocument.RootElement.GetProperty("claims").GetProperty("response")
                    .GetProperty("headers")[0].GetProperty("value").GetString());
        }

        [Fact]
        public void Read_NormalizesChromeShapedEntryWithoutChangingItsClaims()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonObject request = entry["request"].AsObject();
            const string SourceUrl = "HTTPS://EXAMPLE.test/a/../path?first=1&first=2";
            request["method"] = "POST";
            request["url"] = SourceUrl;
            request["httpVersion"] = "http/1.1";
            request["headers"] = SyntheticHar.Headers(
                (":authority", "example.test"),
                (":method", "POST"),
                (":path", "/path"),
                (":scheme", "https"),
                ("Host", "example.test"),
                ("Content-Type", "text/plain"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["params"] = SyntheticHar.NameValues(("ignored", "value")),
                ["text"] = "text wins",
            };
            request["bodySize"] = 9;
            JsonObject response = entry["response"].AsObject();
            response["httpVersion"] = "http/2";
            response["headers"].AsArray().Insert(0, new JsonObject
            {
                ["name"] = ":status",
                ["value"] = "200",
            });
            string path = SyntheticHar.Write(directory.Root, "chrome.har", SyntheticHar.Document(entry));
            var diagnostics = new List<OperationDiagnostic>();

            using LoadedInput loaded = new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                AnalysisLimits.Default,
                diagnostics,
                CancellationToken.None);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            string requestHead = record.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
            Assert.StartsWith(
                $"POST {new Uri(SourceUrl).AbsoluteUri} HTTP/1.1\r\n",
                requestHead,
                StringComparison.Ordinal);
            Assert.StartsWith(
                "HTTP/2 200 OK\r\n",
                record.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "\r\n:",
                requestHead,
                StringComparison.Ordinal);
            Assert.Equal(
                Encoding.UTF8.GetBytes("text wins"),
                Body(record, WebServiceCaptureMethod.FieldKey_RequestBody));
            using JsonDocument metadata = JsonDocument.Parse(record.Str(WebProxyCaptureSchema.HarMetadata));
            JsonElement claims = metadata.RootElement.GetProperty("claims");
            Assert.Equal("HTTP/1.1", claims.GetProperty("request").GetProperty("httpVersion").GetString());
            Assert.Contains(
                claims.GetProperty("request").GetProperty("headers").EnumerateArray(),
                header =>
                    header.GetProperty("name").GetString() == ":method" &&
                    header.GetProperty("value").GetString() == "POST");
            Assert.Equal(
                "http/1.1",
                claims.GetProperty("_xmat").GetProperty("claims")
                    .GetProperty("originalRequestHttpVersion").GetString());
            Assert.True(claims.GetProperty("request").GetProperty("postData").TryGetProperty("params", out _));
            Assert.Equal(
                "analysis.input.har-normalized",
                Assert.Single(diagnostics, item => item.Code == "analysis.input.har-normalized").Code);
        }

        [Fact]
        public void Read_UsesRequestMethodWhenHttp2PseudoHeaderDisagrees()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["request"].AsObject()["headers"].AsArray().Insert(0, new JsonObject
            {
                ["name"] = ":method",
                ["value"] = "POST",
            });
            string path = SyntheticHar.Write(
                directory.Root,
                "pseudo-method-disagreement.har",
                SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            string requestHead = record.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
            Assert.StartsWith(
                "GET https://example.test/path?first=1&first=2 HTTP/1.1\r\n",
                requestHead,
                StringComparison.Ordinal);
            Assert.DoesNotContain("\r\n:", requestHead, StringComparison.Ordinal);
            using JsonDocument metadata = JsonDocument.Parse(record.Str(WebProxyCaptureSchema.HarMetadata));
            JsonElement requestClaims = metadata.RootElement.GetProperty("claims").GetProperty("request");
            Assert.Equal("GET", requestClaims.GetProperty("method").GetString());
            Assert.Contains(
                requestClaims.GetProperty("headers").EnumerateArray(),
                header =>
                    header.GetProperty("name").GetString() == ":method" &&
                    header.GetProperty("value").GetString() == "POST");
        }

        [Fact]
        public void Read_DemotesFirefoxTimingQuirksAndKeepsUnknownVersions()
        {
            using var directory = new CliTestDirectory();
            JsonObject negativeWait = FirefoxEntry();
            negativeWait["timings"].AsObject()["wait"] = -0.5;
            JsonObject negativeBlocked = FirefoxEntry();
            negativeBlocked["timings"].AsObject()["blocked"] = -0.25;
            JsonObject sslIncluded = FirefoxEntry();
            sslIncluded["time"] = 12;
            sslIncluded["timings"] = SyntheticHar.Timings(
                send: 1,
                wait: 2,
                receive: 3,
                connect: 4,
                ssl: 2);
            JsonObject missingTimings = FirefoxEntry();
            missingTimings["timings"] = new JsonObject();
            JsonObject missingMimeType = FirefoxEntry();
            JsonObject missingMimeContent = missingMimeType["response"].AsObject()["content"].AsObject();
            missingMimeContent.Remove("mimeType");
            missingMimeType["response"].AsObject()["headers"] = new JsonArray();
            string path = SyntheticHar.Write(
                directory.Root,
                "firefox.har",
                SyntheticHar.Document(
                    negativeWait,
                    negativeBlocked,
                    sslIncluded,
                    missingTimings,
                    missingMimeType));
            var diagnostics = new List<OperationDiagnostic>();

            using LoadedInput loaded = new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                AnalysisLimits.Default,
                diagnostics,
                CancellationToken.None);

            IDataRecord[] records = Assert.Single(loaded.Devices).Records.ToArray();
            Assert.Equal(5, records.Length);
            Assert.All(records, record =>
            {
                Assert.StartsWith(
                    "GET https://example.test/path?first=1&first=2 HTTP/1.1\r\n",
                    record.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders),
                    StringComparison.Ordinal);
                Assert.StartsWith(
                    "HTTP/1.1 200 OK\r\n",
                    record.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
                    StringComparison.Ordinal);
            });
            Assert.All(
                records.Take(4),
                record => Assert.Equal(
                    string.Empty,
                    record.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp)));
            Assert.NotEqual(
                string.Empty,
                records[4].Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp));
            OperationDiagnostic warning = Assert.Single(
                diagnostics,
                item => item.Code == "analysis.input.har-timing-unavailable");
            Assert.Contains("4 HAR", warning.Message, StringComparison.Ordinal);
            OperationDiagnostic normalization = Assert.Single(
                diagnostics,
                item => item.Code == "analysis.input.har-normalized");
            Assert.Contains("2 HAR", normalization.Message, StringComparison.Ordinal);
            using JsonDocument missingTimingMetadata = JsonDocument.Parse(
                records[3].Str(WebProxyCaptureSchema.HarMetadata));
            Assert.Empty(
                missingTimingMetadata.RootElement.GetProperty("claims").GetProperty("timings").EnumerateObject());
            using JsonDocument missingMimeMetadata = JsonDocument.Parse(
                records[4].Str(WebProxyCaptureSchema.HarMetadata));
            Assert.False(
                missingMimeMetadata.RootElement.GetProperty("claims").GetProperty("response")
                    .GetProperty("content").TryGetProperty("mimeType", out _));
            Assert.Equal(
                "unknown",
                missingMimeMetadata.RootElement.GetProperty("availability")
                    .GetProperty("responseMimeType").GetString());

            static JsonObject FirefoxEntry()
            {
                JsonObject result = SyntheticHar.Entry();
                result["request"].AsObject()["httpVersion"] = string.Empty;
                result["response"].AsObject()["httpVersion"] = string.Empty;
                return result;
            }
        }

        [Fact]
        public void Read_SkipsWebSocketEntriesAndReportsTheirCount()
        {
            using var directory = new CliTestDirectory();
            JsonObject websocket = SyntheticHar.Entry();
            websocket["request"].AsObject()["url"] = "wss://example.test/socket";
            string path = SyntheticHar.Write(
                directory.Root,
                "websocket.har",
                SyntheticHar.Document(SyntheticHar.Entry(), websocket));
            var diagnostics = new List<OperationDiagnostic>();

            using LoadedInput loaded = new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                AnalysisLimits.Default,
                diagnostics,
                CancellationToken.None);

            Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.Equal(
                "analysis.input.har-websocket-skipped",
                Assert.Single(diagnostics, item => item.Code == "analysis.input.har-websocket-skipped").Code);
        }

        [Fact]
        public void Read_NormalizesIsoStartedDateTimeAndRejectsValuesWithoutADateTimeOffset()
        {
            using var directory = new CliTestDirectory();
            JsonObject validEntry = SyntheticHar.Entry();
            validEntry["startedDateTime"] = "2026-12-18T12:00:00Z";
            string validPath = SyntheticHar.Write(
                directory.Root,
                "iso-time.har",
                SyntheticHar.Document(validEntry));
            using LoadedInput loaded = Read(validPath);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            using JsonDocument metadata = JsonDocument.Parse(record.Str(WebProxyCaptureSchema.HarMetadata));
            Assert.Equal(
                "2026-12-18T12:00:00.0000000+00:00",
                metadata.RootElement.GetProperty("claims").GetProperty("startedDateTime").GetString());
            foreach (string value in new[]
            {
                "2026",
                "2026-12-18",
                "2026-12-18T12:00:00",
                "2026-12-18 12:00:00Z",
            })
            {
                JsonObject invalidEntry = SyntheticHar.Entry();
                invalidEntry["startedDateTime"] = value;
                string invalidPath = SyntheticHar.Write(
                    directory.Root,
                    "invalid-" + value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".har",
                    SyntheticHar.Document(invalidEntry));
                AssertInputFailure(invalidPath, AnalysisLimits.Default, "analysis.input.malformed");
            }
        }

        [Fact]
        public void Read_ReportsUnsupportedHarVersionSeparately()
        {
            using var directory = new CliTestDirectory();
            JsonObject document = SyntheticHar.Document(SyntheticHar.Entry());
            document["log"].AsObject()["version"] = "1.1";
            string path = SyntheticHar.Write(directory.Root, "unsupported.har", document);

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.unsupported");
            Assert.Equal(
                "HAR_IMPORT_LIMIT",
                MainWindow.HarImportFailureMessageKey(
                    new QueryException(QueryError.ResultLimit, "limit")));
            Assert.Equal(
                "HAR_IMPORT_MALFORMED",
                MainWindow.HarImportFailureMessageKey(
                    new CaptureFileException(CaptureFileFailure.InvalidCapture)));
            Assert.Equal(
                "HAR_IMPORT_UNSUPPORTED",
                MainWindow.HarImportFailureMessageKey(
                    new CaptureFileException(CaptureFileFailure.UnsupportedVersion)));
            Assert.Equal(
                "HAR_IMPORT_FAILED",
                MainWindow.HarImportFailureMessageKey(
                    new QueryException(QueryError.SourceBusy, "busy")));
            Assert.Equal(
                "HAR_IMPORT_FAILED",
                MainWindow.HarImportFailureMessageKey(new IOException("read failed")));
            Assert.Equal(
                "HAR_IMPORT_FAILED",
                MainWindow.HarImportFailureMessageKey(
                    new CaptureFileException(CaptureFileFailure.Unavailable)));
        }

        [Fact]
        public void ImportNoticeIncludesNormalizationAndPagesDropped()
        {
            string notice = WebServiceCaptureMethod.HarImportNotice(
                pagesDropped: true,
                normalizedEntries: 2,
                timingUnavailableEntries: 1,
                skippedWebSocketEntries: 3,
                skippedData: false);

            Assert.Contains(
                Localization.GetLocalizedString("HAR_IMPORT_NORMALIZATION_NOTICE", 2, 1, 3),
                notice,
                StringComparison.Ordinal);
            Assert.Contains(
                Localization.GetLocalizedString("HAR_IMPORT_PAGES_DROPPED"),
                notice,
                StringComparison.Ordinal);
        }

        [Fact]
        public void Read_AcceptsTheDocumentedTimingToleranceAndExcludesSslFromTheSum()
        {
            using var directory = new CliTestDirectory();
            JsonObject below = SyntheticHar.Entry();
            below["time"] = 6.000999;
            JsonObject boundary = SyntheticHar.Entry();
            boundary["time"] = 6.001;
            boundary["timings"] = SyntheticHar.Timings(send: 1.0004, wait: 2.0003, receive: 3.0003, ssl: 9);
            JsonObject unavailable = SyntheticHar.Entry();
            unavailable["timings"] = SyntheticHar.Timings(send: 1, wait: 2, receive: 3, dns: -1);
            string belowPath = SyntheticHar.Write(directory.Root, "rounding.har", SyntheticHar.Document(below));
            string boundaryPath = SyntheticHar.Write(directory.Root, "boundary.har", SyntheticHar.Document(boundary));
            string unavailablePath = SyntheticHar.Write(
                directory.Root,
                "optional-unavailable.har",
                SyntheticHar.Document(unavailable));

            using LoadedInput belowLoaded = Read(belowPath);
            using LoadedInput boundaryLoaded = Read(boundaryPath);
            using LoadedInput unavailableLoaded = Read(unavailablePath);

            Assert.Single(Assert.Single(belowLoaded.Devices).Records);
            Assert.Single(Assert.Single(boundaryLoaded.Devices).Records);
            Assert.Single(Assert.Single(unavailableLoaded.Devices).Records);
        }

        [Theory]
        [InlineData("placeholder-nonzero")]
        [InlineData("timestamp-overflow")]
        public void Read_RejectsInvalidTimingClaimsAtomically(string kind)
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            switch (kind)
            {
                case "placeholder-nonzero":
                    entry["_xmat"] = ZeroPlaceholder(25);
                    break;
                case "timestamp-overflow":
                    entry["startedDateTime"] = "9999-12-31T23:59:59.9999999Z";
                    entry["time"] = 6;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
            string path = SyntheticHar.Write(
                directory.Root,
                kind + ".har",
                SyntheticHar.Document(SyntheticHar.Entry(), SyntheticHar.Entry(), entry));

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.malformed");
        }

        [Fact]
        public void Read_RejectsDuplicateJsonKeysAndInvalidUtf8()
        {
            using var directory = new CliTestDirectory();
            string valid = SyntheticHar.Document(SyntheticHar.Entry()).ToJsonString();
            string duplicate = valid.Replace(
                "\"method\":\"GET\"",
                "\"method\":\"GET\",\"method\":\"POST\"",
                StringComparison.Ordinal);
            string duplicateLog = valid.Replace(
                "\"version\":\"1.2\"",
                "\"version\":\"1.2\",\"version\":\"1.2\"",
                StringComparison.Ordinal);
            string duplicateEntry = valid.Replace(
                $"\"startedDateTime\":\"{SyntheticHar.Started}\"",
                $"\"startedDateTime\":\"{SyntheticHar.Started}\",\"startedDateTime\":\"{SyntheticHar.Started}\"",
                StringComparison.Ordinal);
            Assert.NotEqual(valid, duplicate);
            Assert.NotEqual(valid, duplicateLog);
            Assert.NotEqual(valid, duplicateEntry);
            string duplicatePath = SyntheticHar.WriteBytes(
                directory.Root,
                "duplicate.har",
                StrictUtf8.GetBytes(duplicate));
            string duplicateLogPath = SyntheticHar.WriteBytes(
                directory.Root,
                "duplicate-log.har",
                StrictUtf8.GetBytes(duplicateLog));
            string duplicateEntryPath = SyntheticHar.WriteBytes(
                directory.Root,
                "duplicate-entry.har",
                StrictUtf8.GetBytes(duplicateEntry));
            byte[] validBytes = StrictUtf8.GetBytes(valid);
            byte[] marker = "example.test"u8.ToArray();
            int at = validBytes.AsSpan().IndexOf(marker);
            Assert.True(at >= 0);
            byte[] invalid = new byte[validBytes.Length + 1];
            validBytes.AsSpan(0, at).CopyTo(invalid);
            invalid[at] = 0xC3;
            invalid[at + 1] = 0x28;
            validBytes.AsSpan(at + 1).CopyTo(invalid.AsSpan(at + 2));
            string invalidPath = SyntheticHar.WriteBytes(directory.Root, "invalid-utf8.har", invalid);

            AssertInputFailure(duplicatePath, AnalysisLimits.Default, "analysis.input.malformed");
            AssertInputFailure(duplicateLogPath, AnalysisLimits.Default, "analysis.input.malformed");
            AssertInputFailure(duplicateEntryPath, AnalysisLimits.Default, "analysis.input.malformed");
            AssertInputFailure(invalidPath, AnalysisLimits.Default, "analysis.input.malformed");
        }

        [Theory]
        [MemberData(nameof(LoneSurrogateCodeUnits))]
        public void Read_RejectsLoneSurrogateEscapes(int[] codeUnits)
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["request"].AsObject()["url"] = "https://example.test/SURROGATE_SLOT";
            string valid = SyntheticHar.Document(entry).ToJsonString();
            string escaped = string.Concat(codeUnits.Select(value => $"\\u{value:X4}"));
            string hostile = valid.Replace("SURROGATE_SLOT", escaped, StringComparison.Ordinal);
            Assert.NotEqual(valid, hostile);
            string path = SyntheticHar.WriteBytes(directory.Root, "surrogate.har", Encoding.ASCII.GetBytes(hostile));

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.malformed");
        }

        [Theory]
        [MemberData(nameof(UnsafeHeadValues))]
        public void Read_RejectsCrLfAndNulInOperationalHeadValues(string member, int[] codeUnits)
        {
            const string Slot = "UNSAFE_SLOT";
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonObject request = entry["request"].AsObject();
            JsonObject response = entry["response"].AsObject();
            switch (member)
            {
                case "method":
                    request["method"] = Slot;
                    break;
                case "url":
                    request["url"] = Slot;
                    break;
                case "requestVersion":
                    request["httpVersion"] = Slot;
                    break;
                case "requestHeaderName":
                    request["headers"].AsArray()[0].AsObject()["name"] = Slot;
                    break;
                case "requestHeaderValue":
                    request["headers"].AsArray()[0].AsObject()["value"] = Slot;
                    break;
                case "responseVersion":
                    response["httpVersion"] = Slot;
                    break;
                case "statusText":
                    response["statusText"] = Slot;
                    break;
                case "responseHeaderName":
                    response["headers"].AsArray()[0].AsObject()["name"] = Slot;
                    break;
                case "responseHeaderValue":
                    response["headers"].AsArray()[0].AsObject()["value"] = Slot;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(member));
            }
            string validRaw = entry.ToJsonString();
            string escaped = string.Concat(codeUnits.Select(unit => $"\\u{unit:X4}"));
            string raw = validRaw.Replace(Slot, escaped, StringComparison.Ordinal);
            Assert.NotEqual(validRaw, raw);
            string validDocument = SyntheticHar.Document().ToJsonString();
            string document = validDocument
                .Replace("[]", $"[{raw}]", StringComparison.Ordinal);
            Assert.NotEqual(validDocument, document);
            string path = SyntheticHar.WriteBytes(directory.Root, member + ".har", Encoding.ASCII.GetBytes(document));

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.malformed");
        }

        [Theory]
        [InlineData("request")]
        [InlineData("response")]
        public void Read_RejectsNonAsciiHttpVersions(string message)
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry[message].AsObject()["httpVersion"] = "HTTP/1.\u00e9";
            string path = SyntheticHar.Write(
                directory.Root,
                "non-ascii-" + message + "-version.har",
                SyntheticHar.Document(entry));

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.unsupported");
        }

        [Fact]
        public void Read_AllowsHtabInStatusText()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["response"].AsObject()["statusText"] = "Not\tFound";
            string path = SyntheticHar.Write(
                directory.Root,
                "status-text-tab.har",
                SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            Assert.StartsWith(
                "HTTP/1.1 200 Not\tFound\r\n",
                Assert.Single(Assert.Single(loaded.Devices).Records)
                    .Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
                StringComparison.Ordinal);
        }

        [Fact]
        public void Read_RejectsContradictoryStandardAndPrivateRequestBodies()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = "standard",
            };
            entry["_xmat"] = new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["requestBody"] = new JsonObject
                {
                    ["encoding"] = "base64",
                    ["data"] = Convert.ToBase64String("private"u8),
                    ["byteLength"] = 7,
                },
            };
            string path = SyntheticHar.Write(directory.Root, "contradictory.har", SyntheticHar.Document(entry));

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.malformed");
        }

        [Fact]
        public void Read_PrivateRequestBodyKeepsItsContentCodingButDropsTransferFraming()
        {
            using var directory = new CliTestDirectory();
            byte[] body = SyntheticHar.Compress("gzip", new byte[] { 0, 1, 2, 3 });
            JsonObject entry = SyntheticHar.Entry();
            JsonObject request = entry["request"].AsObject();
            request["headers"] = SyntheticHar.Headers(
                ("Host", "example.test"),
                ("Content-Encoding", "gzip"),
                ("Transfer-Encoding", "chunked"),
                ("Content-Length", body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            request["bodySize"] = body.Length;
            entry["_xmat"] = new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["requestBody"] = new JsonObject
                {
                    ["encoding"] = "base64",
                    ["data"] = Convert.ToBase64String(body),
                    ["byteLength"] = body.Length,
                },
            };
            string path = SyntheticHar.Write(directory.Root, "private-request.har", SyntheticHar.Document(entry));

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            string head = record.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
            Assert.Contains("Content-Encoding: gzip", head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Transfer-Encoding", head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Content-Length", head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(body, Body(record, WebServiceCaptureMethod.FieldKey_RequestBody));
            Assert.Contains("xmat-base64", record.Str("HarMetadata"), StringComparison.Ordinal);
        }

        [Fact]
        public void Read_RejectsDepthUrlScalarEntryAggregateAndMessageLimits()
        {
            using var directory = new CliTestDirectory();
            JsonObject deepEntry = SyntheticHar.Entry();
            JsonNode nested = JsonValue.Create("leaf");
            for (var depth = 0; depth < 65; depth++)
            {
                nested = new JsonArray(nested);
            }
            deepEntry["_deep"] = nested;
            string deep = SyntheticHar.Write(directory.Root, "deep.har", SyntheticHar.Document(deepEntry));

            JsonObject urlEntry = SyntheticHar.Entry();
            urlEntry["request"].AsObject()["url"] = "https://example.test/" + new string('u', 64 * 1024);
            string url = SyntheticHar.Write(directory.Root, "url.har", SyntheticHar.Document(urlEntry));

            JsonObject scalarEntry = SyntheticHar.Entry();
            scalarEntry["_large"] = new string('s', Mib + 1);
            string scalar = SyntheticHar.Write(directory.Root, "scalar.har", SyntheticHar.Document(scalarEntry));

            JsonObject nameEntry = SyntheticHar.Entry();
            nameEntry["_" + new string('n', 256)] = "value";
            string propertyName = SyntheticHar.Write(
                directory.Root,
                "property-name.har",
                SyntheticHar.Document(nameEntry));

            JsonObject entryBudgetEntry = SyntheticHar.Entry();
            entryBudgetEntry["_padding"] = new string('p', 2048);
            string entryBudget = SyntheticHar.Write(
                directory.Root,
                "entry-budget.har",
                SyntheticHar.Document(entryBudgetEntry));

            string records = SyntheticHar.Write(
                directory.Root,
                "records.har",
                SyntheticHar.Document(SyntheticHar.Entry(), SyntheticHar.Entry()));

            JsonObject first = SyntheticHar.Entry();
            first["response"].AsObject()["content"] = TextContent(new string('a', 800));
            JsonObject second = SyntheticHar.Entry();
            second["response"].AsObject()["content"] = TextContent(new string('b', 800));
            string aggregate = SyntheticHar.Write(
                directory.Root,
                "aggregate.har",
                SyntheticHar.Document(first, second));

            JsonObject messageEntry = SyntheticHar.Entry();
            messageEntry["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = new string('m', 16 * Mib),
            };
            string message = SyntheticHar.Write(directory.Root, "message.har", SyntheticHar.Document(messageEntry));

            AssertInputFailure(deep, AnalysisLimits.Default, "analysis.input.limit");
            AssertInputFailure(url, AnalysisLimits.Default, "analysis.input.limit");
            AssertInputFailure(scalar, AnalysisLimits.Default, "analysis.input.limit");
            AssertInputFailure(propertyName, AnalysisLimits.Default, "analysis.input.limit");
            AssertInputFailure(
                entryBudget,
                new AnalysisLimits(4 * Mib, 1024, 4 * Mib, 10),
                "analysis.input.limit");
            AssertInputFailure(records, AnalysisLimits.Default with { MaxRecords = 1 }, "analysis.input.limit");
            AssertInputFailure(
                aggregate,
                new AnalysisLimits(4 * Mib, 64 * 1024, 1500, 10),
                "analysis.input.limit");
            AssertInputFailure(message, AnalysisLimits.Default, "analysis.input.limit");
            AssertInputFailure(
                deep,
                new AnalysisLimits(new FileInfo(deep).Length - 1, 128 * Mib, 256 * Mib, 100_000),
                "analysis.input.too-large");
        }

        [Fact]
        public void Read_RejectsBase64ExpansionPastTheReconstructedMessageLimit()
        {
            using var directory = new CliTestDirectory();
            byte[] decoded = new byte[(16 * Mib) + 1];
            JsonObject entry = SyntheticHar.Entry();
            entry["response"].AsObject()["content"] = new JsonObject
            {
                ["size"] = decoded.Length,
                ["mimeType"] = "application/octet-stream",
                ["text"] = Convert.ToBase64String(decoded),
                ["encoding"] = "base64",
            };
            string path = SyntheticHar.Write(directory.Root, "base64-bomb.har", SyntheticHar.Document(entry));

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.limit");
        }

        [Fact]
        public void Read_RejectsOutOfRangeRequiredNumber()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteRawTime(
                directory.Root,
                "out-of-range-time.har",
                "1e30");

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.malformed");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Read_RejectsNonFiniteNumbersInRetainedAndSkippedFields(bool skipped)
        {
            const string Slot = "NONFINITE_NUMBER_SLOT";
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonObject document = SyntheticHar.Document(entry);
            if (skipped)
            {
                document["log"].AsObject()["pages"] = new JsonArray(new JsonObject
                {
                    ["value"] = Slot,
                });
            }
            else
            {
                entry["_value"] = Slot;
            }
            string raw = document.ToJsonString()
                .Replace($"\"{Slot}\"", "1e999", StringComparison.Ordinal);
            string path = SyntheticHar.WriteBytes(
                directory.Root,
                skipped ? "nonfinite-skipped.har" : "nonfinite-retained.har",
                Encoding.UTF8.GetBytes(raw));

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.malformed");
        }

        [Fact]
        public void Read_AcceptsMaximumNumberAndRefusesOneByteMore()
        {
            using var directory = new CliTestDirectory();
            string maximum = "1." + new string('0', HarCaptureReader.MaximumNumberBytes - 2);
            string accepted = SyntheticHar.WriteRawNumberExtension(
                directory.Root,
                "maximum-number.har",
                maximum);
            string refused = SyntheticHar.WriteRawNumberExtension(
                directory.Root,
                "number-over-limit.har",
                "1." + new string('0', HarCaptureReader.MaximumNumberBytes - 1));

            using LoadedInput loaded = Read(accepted);

            Assert.Single(Assert.Single(loaded.Devices).Records);
            AssertInputFailure(refused, AnalysisLimits.Default, "analysis.input.limit");
        }

        [Fact]
        public void Read_RefusesOversizedNumberAcrossTheFirstBuffer()
        {
            using var directory = new CliTestDirectory();
            string number = "1" + new string('0', HarCaptureReader.MaximumNumberBytes);
            string path = SyntheticHar.WriteRawNumberExtension(
                directory.Root,
                "number-over-limit-boundary.har",
                number,
                numberStart: (64 * 1024) - 2);

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.limit");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Read_EnforcesNumberLimitAtFirstBufferEnd(bool overLimit)
        {
            using var directory = new CliTestDirectory();
            int length = HarCaptureReader.MaximumNumberBytes + (overLimit ? 1 : 0);
            string number = "0." + new string('0', length - 2);
            string path = SyntheticHar.WriteRawNumberExtension(
                directory.Root,
                overLimit ? "number-boundary-over.har" : "number-boundary.har",
                overLimit ? number + "x" : number,
                numberStart: HarCaptureReader.InitialTokenBufferBytes -
                    (HarCaptureReader.MaximumNumberBytes + (overLimit ? 1 : 0)));

            if (overLimit)
            {
                AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.limit");
            }
            else
            {
                using LoadedInput loaded = Read(path);
                Assert.Single(Assert.Single(loaded.Devices).Records);
            }
        }

        [Fact]
        public void Read_RefusesMultiMegabyteNumberBeforeBufferGrowth()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteRawNumberExtension(
                directory.Root,
                "multi-megabyte-number.har",
                "1" + new string('0', 4_999_999));
            long before = GC.GetAllocatedBytesForCurrentThread();

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.limit");

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.InRange(allocated, 0, 2L * Mib);
        }

        [Fact]
        public void Read_RawNumbersChargeAdditionalStructuralOverhead()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteNumberArrayExtension(
                directory.Root,
                "raw-number-overhead.har",
                values: 1000,
                value: "1e0");
            var limits = new AnalysisLimits(4 * Mib, 200 * 1024, 4 * Mib, 10);

            AssertInputFailure(path, limits, "analysis.input.limit");
        }

        [Fact]
        public void Read_CanonicalNumbersDoNotPayRawNumberStructuralOverhead()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteNumberArrayExtension(
                directory.Root,
                "canonical-number-overhead.har",
                values: 1000,
                value: "1");
            var limits = new AnalysisLimits(4 * Mib, 200 * 1024, 4 * Mib, 10);

            using LoadedInput loaded = new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                limits,
                new List<OperationDiagnostic>(),
                CancellationToken.None);

            Assert.Single(Assert.Single(loaded.Devices).Records);
        }

        [Fact]
        public void Read_SkippedRawNumbersDoNotPayRetainedStructuralOverhead()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteNumberArrayExtension(
                directory.Root,
                "skipped-number-overhead.har",
                values: 1000,
                value: "1e0",
                skipped: true);
            var limits = new AnalysisLimits(4 * Mib, 200 * 1024, 4 * Mib, 10);

            using LoadedInput loaded = new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                limits,
                new List<OperationDiagnostic>(),
                CancellationToken.None);

            Assert.Single(Assert.Single(loaded.Devices).Records);
        }

        [Fact]
        public async Task Read_RejectsAnEntryOverTheJsonTokenLimitWithoutPublishing()
        {
            using var directory = new CliTestDirectory();
            int baseTokens = CountJsonTokens(SyntheticHar.Entry().ToJsonString());
            int stringsPerEntry = HarCaptureReader.MaximumTokensPerEntry + 1 - baseTokens - 2;
            Assert.Equal(
                HarCaptureReader.MaximumTokensPerEntry + 1,
                baseTokens + stringsPerEntry + 2);
            string input = WriteTokenHeavyHar(
                directory.Root,
                "entry-tokens.har",
                entries: 1,
                stringsPerEntry);

            await AssertTokenLimitWithoutPublication(directory, input, "entry-output.xmatcap");
        }

        [Fact]
        public async Task Read_RejectsAFileOverTheJsonTokenLimitWithoutPublishing()
        {
            using var directory = new CliTestDirectory();
            const int entries = 22;
            const int stringsPerEntry = 200_000;
            int entryTokens = CountJsonTokens(SyntheticHar.Entry().ToJsonString()) + stringsPerEntry + 2;
            Assert.True(entryTokens <= HarCaptureReader.MaximumTokensPerEntry);
            Assert.True((long)entries * entryTokens > HarCaptureReader.MaximumTokensPerFile);
            string input = WriteTokenHeavyHar(
                directory.Root,
                "file-tokens.har",
                entries,
                stringsPerEntry);

            await AssertTokenLimitWithoutPublication(directory, input, "file-output.xmatcap");
        }

        [Fact]
        public void Read_AcceptsAFileAboveTheFormerJsonTokenLimit()
        {
            using var directory = new CliTestDirectory();
            const int entries = 9;
            const int stringsPerEntry = 240_000;
            int entryTokens = CountJsonTokens(SyntheticHar.Entry().ToJsonString()) + stringsPerEntry + 2;
            Assert.True((long)entries * entryTokens > 2_097_152);
            Assert.True((long)entries * entryTokens < HarCaptureReader.MaximumTokensPerFile);
            string input = WriteTokenHeavyHar(
                directory.Root,
                "former-file-token-limit.har",
                entries,
                stringsPerEntry);

            using LoadedInput loaded = Read(input);

            Assert.Equal(entries, Assert.Single(loaded.Devices).Records.Count());
        }

        [Fact]
        public async Task Read_ManyNearLimitEntriesStayBoundedByTheFileOrRetainedLimit()
        {
            using var directory = new CliTestDirectory();
            int baseTokens = CountJsonTokens(SyntheticHar.Entry().ToJsonString());
            int stringsPerEntry = HarCaptureReader.MaximumTokensPerEntry - baseTokens - 3;
            int entryTokens = baseTokens + stringsPerEntry + 2;
            Assert.True(entryTokens < HarCaptureReader.MaximumTokensPerEntry);
            int entries = (HarCaptureReader.MaximumTokensPerFile / entryTokens) + 1;
            string input = WriteTokenHeavyHar(
                directory.Root,
                "near-entry-limit-amplification.har",
                entries,
                stringsPerEntry);

            await AssertTokenLimitWithoutPublication(directory, input, "near-entry-limit-output.xmatcap");
        }

        [Fact]
        public void Read_RefusesEscapedSidecarGrowthAtTheEntryBound()
        {
            using var directory = new CliTestDirectory();
            string input = WriteEscapedSidecarHar(
                directory.Root,
                "escaped-sidecar.har",
                strings: 8,
                charactersPerString: 768 * 1024);
            var limits = new AnalysisLimits(32 * Mib, 16 * Mib, 32 * Mib, 10);
            long before = GC.GetAllocatedBytesForCurrentThread();

            AssertInputFailure(input, limits, "analysis.input.limit");

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.InRange(allocated, 0, 64L * Mib);
        }

        [Fact]
        public void Read_LargeEscapeHeavyBodyKeepsSidecarAllocationBounded()
        {
            using var directory = new CliTestDirectory();
            const int BodyCharacters = 16_000_000;
            string path = SyntheticHar.WriteLargeTextBody(
                directory.Root,
                "large-escaped-body.har",
                BodyCharacters,
                '<');
            long before = GC.GetAllocatedBytesForCurrentThread();

            using LoadedInput loaded = Read(path);

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.Equal(BodyCharacters, Body(record, WebServiceCaptureMethod.FieldKey_RequestBody).Length);
            Assert.True(record.Str(WebProxyCaptureSchema.HarMetadata).Length < Mib);
            Assert.InRange(allocated, 0, 192L * Mib);
        }

        [Fact]
        public void Read_EscapedBodyUsesLogicalUtf8ForLimitsAndCharging()
        {
            using var directory = new CliTestDirectory();
            const int BodyCharacters = 11_000_000;
            string path = SyntheticHar.WriteEscapedTextBody(
                directory.Root,
                "escaped-logical-body.har",
                BodyCharacters);
            long before = GC.GetAllocatedBytesForCurrentThread();

            using LoadedInput loaded = Read(path);

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.Equal(BodyCharacters, Body(record, WebServiceCaptureMethod.FieldKey_RequestBody).Length);
            Assert.InRange(allocated, 0, 300L * Mib);
        }

        [Fact]
        public void Read_EscapeHeavyBodyChargesLogicalUtf16Units()
        {
            using var directory = new CliTestDirectory();
            const int BodyCharacters = 5_000_000;
            string path = SyntheticHar.WriteEscapedTextBody(
                directory.Root,
                "escaped-charge-units.har",
                BodyCharacters);
            var limits = AnalysisLimits.Default with
            {
                MaxEntryBytes = 48L * Mib,
                MaxTotalRetainedBytes = 128L * Mib,
            };

            using LoadedInput loaded = new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                limits,
                new List<OperationDiagnostic>(),
                CancellationToken.None);

            Assert.Equal(
                BodyCharacters,
                Body(
                    Assert.Single(Assert.Single(loaded.Devices).Records),
                    WebServiceCaptureMethod.FieldKey_RequestBody).Length);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Read_RejectsOversizedStringsAtTheSameLogicalBoundary(bool escapedPrefix)
        {
            using var directory = new CliTestDirectory();
            string path = escapedPrefix
                ? SyntheticHar.WriteEscapedPrefixLargeTextBody(
                    directory.Root,
                    "oversized-escaped-body.har",
                    60_000_000)
                : SyntheticHar.WriteLargeTextBody(
                    directory.Root,
                    "oversized-unescaped-body.har",
                    60_000_000,
                    'a');
            long before = GC.GetAllocatedBytesForCurrentThread();

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.limit");

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.InRange(allocated, 0, 96L * Mib);
        }

        [Fact]
        public void Read_AcceptsMaximumPropertyNameWhenClosingQuoteEndsTheFirstBuffer()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WritePropertyNameAtFirstBufferBoundary(
                directory.Root,
                "property-name-boundary.har");

            using LoadedInput loaded = Read(path);

            Assert.Single(Assert.Single(loaded.Devices).Records);
        }

        [Fact]
        public void Read_RejectsPropertyNameOverTheLimitAtTheFirstBufferBoundary()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WritePropertyNameAtFirstBufferBoundary(
                directory.Root,
                "property-name-over-limit.har",
                propertyLength: 257);

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.limit");
        }

        [Theory]
        [InlineData(' ')]
        [InlineData('\t')]
        [InlineData('\r')]
        [InlineData('\n')]
        public void Read_AcceptsLongWhitespaceAroundJsonSeparators(char whitespaceCharacter)
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteInterTokenWhitespaceHar(
                directory.Root,
                $"inter-token-whitespace-{(int)whitespaceCharacter}.har",
                whitespace: 100 * 1024,
                whitespaceCharacter: whitespaceCharacter);

            using LoadedInput loaded = Read(path);

            Assert.Single(Assert.Single(loaded.Devices).Records);
        }

        [Fact]
        public void Read_ChargesWhitespaceInsideAStringAgainstTheEntryBudget()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["_spaces"] = new string(' ', 70 * 1024);
            string path = SyntheticHar.Write(
                directory.Root,
                "string-whitespace-budget.har",
                SyntheticHar.Document(entry));
            var limits = new AnalysisLimits(4 * Mib, 128 * 1024, 4 * Mib, 10);

            AssertInputFailure(path, limits, "analysis.input.limit");
        }

        [Fact]
        public void Read_PreservesLargeEscapedStringAcrossRefills()
        {
            using var directory = new CliTestDirectory();
            const int Repetitions = 12_000;
            const string Unit = "\"   \\";
            string path = SyntheticHar.WriteEscapedPatternBody(
                directory.Root,
                "escaped-pattern-body.har",
                Repetitions);

            using LoadedInput loaded = Read(path);

            byte[] body = Body(
                Assert.Single(Assert.Single(loaded.Devices).Records),
                WebServiceCaptureMethod.FieldKey_RequestBody);
            Assert.Equal(string.Concat(Enumerable.Repeat(Unit, Repetitions)), Encoding.UTF8.GetString(body));
        }

        [Fact]
        public void Read_AcceptsEscapedPropertyNameWithLongWhitespaceBeforeColon()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteEscapedPropertyNameGap(
                directory.Root,
                "escaped-property-gap.har",
                whitespace: 100 * 1024);

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            using JsonDocument metadata = JsonDocument.Parse(record.Str(WebProxyCaptureSchema.HarMetadata));
            Assert.Equal(
                0,
                metadata.RootElement.GetProperty("claims").GetProperty("gap-before-colon").GetInt32());
        }

        [Fact]
        public void Read_PreservesPrimitiveAfterWhitespaceAcrossTheFirstBuffer()
        {
            using var directory = new CliTestDirectory();
            string path = SyntheticHar.WriteNumberArrayGapAtBoundary(
                directory.Root,
                "number-array-gap.har");

            using LoadedInput loaded = Read(path);

            IDataRecord record = Assert.Single(Assert.Single(loaded.Devices).Records);
            using JsonDocument metadata = JsonDocument.Parse(record.Str(WebProxyCaptureSchema.HarMetadata));
            JsonElement values = metadata.RootElement.GetProperty("claims").GetProperty("_gap");
            Assert.Equal(1, values[0].GetInt32());
            Assert.Equal(23456, values[1].GetInt32());
        }

        [Theory]
        [InlineData(100)]
        [InlineData(70_000)]
        public void Read_DetectsHarAfterLeadingJsonWhitespace(int whitespace)
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, $"leading-whitespace-{whitespace}.har");
            string document = SyntheticHar.Document(SyntheticHar.Entry()).ToJsonString();
            File.WriteAllText(path, new string(' ', whitespace) + document, StrictUtf8);

            using LoadedInput loaded = Read(path);

            Assert.Single(Assert.Single(loaded.Devices).Records);
        }

        [Fact]
        public void Read_LeavesWhitespaceThenNonJsonUnsupported()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "whitespace-unsupported.bin");
            File.WriteAllText(path, new string(' ', 70_000) + "X", StrictUtf8);

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.unsupported");
        }

        [Fact]
        public void Read_ReportsLimitWhenWhitespaceConsumesTheDetectionBudget()
        {
            using var directory = new CliTestDirectory();
            const int Limit = 1024;
            string path = Path.Join(directory.Root, "whitespace-limit.bin");
            File.WriteAllText(path, new string(' ', Limit), StrictUtf8);
            AnalysisLimits limits = AnalysisLimits.Default with { MaxInputBytes = Limit };

            AssertInputFailure(path, limits, "analysis.input.limit");
        }

        [Fact]
        public void Read_RejectsInvalidUtf8BomBeforeHar()
        {
            using var directory = new CliTestDirectory();
            byte[] document = Encoding.UTF8.GetBytes(
                SyntheticHar.Document(SyntheticHar.Entry()).ToJsonString());
            string path = SyntheticHar.WriteBytes(
                directory.Root,
                "invalid-bom.har",
                new byte[] { 0xEF, 0xBB, 0x20 }.Concat(document).ToArray());

            AssertInputFailure(path, AnalysisLimits.Default, "analysis.input.unsupported");
        }

        [Fact]
        public void Read_DeepLongNamedArrayKeepsPathAllocationBounded()
        {
            using var directory = new CliTestDirectory();
            var values = new JsonArray();
            for (var index = 0; index < 20_000; index++)
            {
                values.Add(string.Empty);
            }
            JsonNode nested = values;
            for (var depth = 0; depth < 48; depth++)
            {
                nested = new JsonObject
                {
                    [new string((char)('a' + depth % 26), 240)] = nested,
                };
            }
            JsonObject entry = SyntheticHar.Entry();
            entry["_deep"] = nested;
            string path = SyntheticHar.Write(
                directory.Root,
                "deep-long-path.har",
                SyntheticHar.Document(entry));
            long before = GC.GetAllocatedBytesForCurrentThread();

            using LoadedInput loaded = Read(path);

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Single(Assert.Single(loaded.Devices).Records);
            Assert.InRange(allocated, 0, 128L * Mib);
        }

        [Fact]
        public async Task Read_MetadataAtTheAcceptedDepthExportsWithoutFallingBack()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonNode nested = JsonValue.Create("leaf");
            for (var depth = 0; depth < 63; depth++)
            {
                nested = new JsonArray(nested);
            }
            entry["_deep"] = nested;
            string input = SyntheticHar.Write(
                directory.Root,
                "accepted-depth.har",
                SyntheticHar.Document(entry));
            string output = Path.Join(directory.Root, "accepted-depth-copy.har");

            OperationResult<ExportCaptureResult> result = await new ExportCaptureSessionsOperation().ExecuteAsync(
                new ExportCaptureRequest(
                    input,
                    null,
                    null,
                    Selection(),
                    CaptureExportFormat.Har,
                    output,
                    ReplaceExisting: false,
                    AnalysisLimits.Default),
                OperationContext.None,
                CancellationToken.None);

            Assert.Equal(OperationOutcome.Succeeded, result.Outcome);
            Assert.True(File.Exists(output));
        }

        [Fact]
        public void ReadMetadataFacts_AllowsEnvelopeTokensButRefusesClaimsOverTheEntryLimitBeforeMaterialization()
        {
            int baseTokens = CountJsonTokens(SyntheticHar.Entry().ToJsonString());
            int acceptedValues = HarCaptureReader.MaximumTokensPerEntry - baseTokens - 2;
            string accepted = MetadataWithArray(acceptedValues, "0");
            string refused = MetadataWithArray(acceptedValues + 1, "\"\"");

            HarCaptureReader.MetadataFacts facts = HarCaptureReader.ReadMetadataFacts(accepted);
            long before = GC.GetAllocatedBytesForCurrentThread();
            HarCaptureException error = Assert.Throws<HarCaptureException>(
                () => HarCaptureReader.ReadMetadata(refused, CancellationToken.None));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(facts.HasValidTimings);
            Assert.Equal(HarCaptureFailure.Limit, error.Failure);
            Assert.InRange(allocated, 0, 16L * Mib);
        }

        [Fact]
        public void ReadMetadataFacts_NumberHeavyOverLimitDoesNotAllocatePerTokenHelpers()
        {
            int baseTokens = CountJsonTokens(SyntheticHar.Entry().ToJsonString());
            int values = HarCaptureReader.MaximumTokensPerEntry - baseTokens - 1;
            string metadata = MetadataWithArray(values, "0e0");
            long before = GC.GetAllocatedBytesForCurrentThread();

            HarCaptureException error = Assert.Throws<HarCaptureException>(
                () => HarCaptureReader.ReadMetadataFacts(metadata));

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(HarCaptureFailure.Limit, error.Failure);
            Assert.InRange(allocated, 0, 4L * Mib);
        }

        private static LoadedInput Read(string path)
        {
            return new CaptureInputReader().Read(
                AnalysisInput.FromFile(path),
                AnalysisLimits.Default,
                new List<OperationDiagnostic>(),
                CancellationToken.None);
        }

        private static byte[] Body(IDataRecord record, string field)
        {
            string value = record.Str(field);
            return string.IsNullOrEmpty(value) ? Array.Empty<byte>() : Convert.FromBase64String(value);
        }

        private static JsonObject TextContent(string text) => new()
        {
            ["size"] = Encoding.UTF8.GetByteCount(text),
            ["mimeType"] = "text/plain; charset=utf-8",
            ["text"] = text,
        };

        private static JsonObject ZeroPlaceholder(double elapsed) => new()
        {
            ["schema"] = SyntheticHar.Schema,
            ["availability"] = new JsonObject
            {
                ["timing"] = "xmat-elapsed",
                ["harTimings"] = "zero-placeholder",
            },
            ["claims"] = new JsonObject
            {
                ["elapsedMilliseconds"] = elapsed,
            },
        };

        private static int CountJsonTokens(string json)
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
            int count = 0;
            while (reader.Read())
            {
                if (reader.TokenType is not JsonTokenType.EndObject and not JsonTokenType.EndArray)
                {
                    count++;
                }
            }
            return count;
        }

        private static string MetadataWithArray(int values, string scalar)
        {
            const string Slot = "NUMBER_ARRAY_SLOT";
            JsonObject claims = SyntheticHar.Entry();
            claims["_x"] = Slot;
            JsonObject metadata = new()
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = claims,
                ["availability"] = new JsonObject
                {
                    ["timing"] = "har-total",
                    ["harTimings"] = "reported",
                    ["responseHead"] = "synthesized-har-decoded",
                },
            };
            string valid = metadata.ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            var array = new StringBuilder(checked((values * (scalar.Length + 1)) + 2));
            array.Append('[');
            for (var index = 0; index < values; index++)
            {
                if (index != 0)
                {
                    array.Append(',');
                }
                array.Append(scalar);
            }
            array.Append(']');
            string result = valid.Replace(quotedSlot, array.ToString(), StringComparison.Ordinal);
            Assert.NotEqual(valid, result);
            return result;
        }

        private static async Task AssertTokenLimitWithoutPublication(
            CliTestDirectory directory,
            string input,
            string outputName)
        {
            string output = Path.Join(directory.Root, outputName);
            OperationResult<ExportCaptureResult> result = await new ExportCaptureSessionsOperation().ExecuteAsync(
                new ExportCaptureRequest(
                    input,
                    null,
                    null,
                    Selection(),
                    CaptureExportFormat.Xmatcap,
                    output,
                    ReplaceExisting: false,
                    AnalysisLimits.Default),
                OperationContext.None,
                CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(CaptureExportErrorCodes.InputLimit, Assert.Single(result.Diagnostics).Code);
            Assert.False(File.Exists(output));
        }

        private static string WriteTokenHeavyHar(
            string directory,
            string fileName,
            int entries,
            int stringsPerEntry)
        {
            string entry = SyntheticHar.Entry().ToJsonString();
            int end = entry.LastIndexOf('}');
            Assert.True(end > 0);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            writer.Write(
                "{\"log\":{\"version\":\"1.2\",\"creator\":{\"name\":\"token-test\",\"version\":\"1\"},\"entries\":[");
            for (var entryIndex = 0; entryIndex < entries; entryIndex++)
            {
                if (entryIndex != 0)
                {
                    writer.Write(',');
                }
                writer.Write(entry.AsSpan(0, end));
                writer.Write(",\"_x\":[");
                for (var stringIndex = 0; stringIndex < stringsPerEntry; stringIndex++)
                {
                    if (stringIndex != 0)
                    {
                        writer.Write(',');
                    }
                    writer.Write("\"\"");
                }
                writer.Write("]}");
            }
            writer.Write("]}}");
            return path;
        }

        private static string WriteEscapedSidecarHar(
            string directory,
            string fileName,
            int strings,
            int charactersPerString)
        {
            string entry = SyntheticHar.Entry().ToJsonString();
            int end = entry.LastIndexOf('}');
            Assert.True(end > 0);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            writer.Write(
                "{\"log\":{\"version\":\"1.2\",\"creator\":{\"name\":\"escape-test\",\"version\":\"1\"},\"entries\":[");
            writer.Write(entry.AsSpan(0, end));
            writer.Write(",\"_escaped\":[");
            string value = new string('<', charactersPerString);
            for (var index = 0; index < strings; index++)
            {
                if (index != 0)
                {
                    writer.Write(',');
                }
                writer.Write('"');
                writer.Write(value);
                writer.Write('"');
            }
            writer.Write("]}]}}");
            return path;
        }

        private static void AssertInputFailure(string path, AnalysisLimits limits, string code)
        {
            CaptureInputException exception = Assert.Throws<CaptureInputException>(() =>
                new CaptureInputReader().Read(
                    AnalysisInput.FromFile(path),
                    limits,
                    new List<OperationDiagnostic>(),
                    CancellationToken.None));
            Assert.Equal(code, exception.Code);
        }
    }
}
