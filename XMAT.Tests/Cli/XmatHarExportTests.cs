// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XMAT.Cli;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Analysis;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.SharedInterfaces;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Cli
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class XmatHarExportTests
    {
        [Fact]
        public async Task AnalyzeAcceptsHarThroughTheSharedInputReader()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            JsonObject request = entry["request"].AsObject();
            request["url"] = "https://userpresence.xboxlive.com/path";
            request["headers"] = SyntheticHar.Headers(
                ("Host", "userpresence.xboxlive.com"),
                ("User-Agent", "XboxServicesAPI"));
            string input = SyntheticHar.Write(
                directory.Root,
                "analysis.har",
                SyntheticHar.Document(entry));

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "analyze",
                Path.GetFileName(input),
                "--out",
                "analysis");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            JsonElement report = run.Json();
            Assert.Equal("har", report.GetProperty("input").GetProperty("kind").GetString());
            Assert.Equal(1, report.GetProperty("totals").GetProperty("calls").GetInt32());
        }

        [Fact]
        public async Task NativeTimingDefaultsToAtomicRefusalAndExplicitLossUsesMarkedZeroPlaceholders()
        {
            using var directory = new CliTestDirectory();
            string input = SyntheticCaptures.WriteXmatcap(
                directory.Root,
                "native.xmatcap",
                new SyntheticXmatcapOptions(RequestsPerDevice: 1));

            XmatRun strict = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "strict.har",
                "--format",
                "har");
            XmatRun lossy = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "lossy.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            Assert.NotEqual(CliExitCodes.Success, strict.ExitCode);
            Assert.Contains("export.har.timings-unavailable", strict.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "strict.har")));
            CliAssert.ExitCode(CliExitCodes.Success, lossy);
            JsonElement warning = Assert.Single(lossy.Json().GetProperty("warnings").EnumerateArray());
            Assert.Equal("export.har.timing-compatibility", warning.GetProperty("code").GetString());
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "lossy.har")));
            JsonElement entry = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.Equal(0m, entry.GetProperty("time").GetDecimal());
            JsonElement timings = entry.GetProperty("timings");
            Assert.Equal(0m, timings.GetProperty("send").GetDecimal());
            Assert.Equal(0m, timings.GetProperty("wait").GetDecimal());
            Assert.Equal(0m, timings.GetProperty("receive").GetDecimal());
            string extension = entry.GetProperty("_xmat").GetRawText();
            Assert.Contains("zero-placeholder", extension, StringComparison.Ordinal);
            Assert.Contains("\"elapsedMilliseconds\":25", extension, StringComparison.Ordinal);
            Assert.Contains("\"timing\":\"xmat-elapsed\"", extension, StringComparison.Ordinal);
        }

        [Fact]
        public async Task UninspectableHeaderHistorySurvivesHarRoundTripAndKeepsSanitizedExportsOpaque()
        {
            const string Marker = "har-header-history-marker";
            using var directory = new CliTestDirectory();
            var session = new ProxyConnectionModel(
                1,
                "200",
                new DateTime(2026, 12, 18, 12, 0, 1, DateTimeKind.Utc),
                TimeSpan.FromMilliseconds(25),
                "https",
                "example.test:443",
                "GET",
                "/history",
                $"GET /history HTTP/1.1\r\nHost: example.test\r\nX-History: {Marker}\r\n\r\n",
                Array.Empty<byte>(),
                $"HTTP/1.1 200 OK\r\nX-History: {Marker}\r\nContent-Type: text/plain\r\n\r\n",
                "ok"u8.ToArray(),
                "127.0.0.1")
            {
                RecordRowId = 1,
            };
            session.SetHeaderProvenance(HeaderProvenance.Uninspectable);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "header-history.xmatcap",
                [session]);

            XmatRun plain = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "header-history.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, plain);
            string plainPath = Path.Join(directory.Root, "header-history.har");
            string plainText = File.ReadAllText(plainPath);
            Assert.Contains(Marker, plainText, StringComparison.Ordinal);
            using (JsonDocument document = JsonDocument.Parse(plainText))
            {
                JsonElement entry = Assert.Single(
                    document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
                Assert.Equal("uninspectable", HeaderHistory(entry));
            }
            ProxyConnectionModel restored = ReadHar(plainPath);
            Assert.Equal(HeaderProvenance.Uninspectable, restored.HeaderProvenance);

            XmatRun reexport = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(plainPath),
                "--out",
                "header-history-reexport.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");
            XmatRun sanitizedSaz = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(plainPath),
                "--out",
                "header-history-sanitized.saz",
                "--format",
                "sanitized-saz");
            XmatRun sanitizedHar = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(plainPath),
                "--out",
                "header-history-sanitized.har",
                "--format",
                "sanitized-har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, reexport);
            CliAssert.ExitCode(CliExitCodes.Success, sanitizedSaz);
            CliAssert.ExitCode(CliExitCodes.Success, sanitizedHar);
            string reexportPath = Path.Join(directory.Root, "header-history-reexport.har");
            using (JsonDocument document = JsonDocument.Parse(
                File.ReadAllBytes(reexportPath)))
            {
                JsonElement entry = Assert.Single(
                    document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
                AssertUniqueXmatIdentityFields(entry);
                Assert.Equal("uninspectable", HeaderHistory(entry));
            }
            ProxyConnectionModel reimported = ReadHar(reexportPath);
            Assert.Equal(HeaderProvenance.Uninspectable, reimported.HeaderProvenance);
            ProxyConnectionModel sanitized = Assert.Single(FiddlerSazHandler.ImportSazFile(
                Path.Join(directory.Root, "header-history-sanitized.saz"),
                CancellationToken.None));
            Assert.Equal(HeaderProvenance.Uninspectable, sanitized.HeaderProvenance);
            Assert.DoesNotContain(
                Marker,
                sanitized.RequestLineAndHeaders + sanitized.ResponseLineAndHeaders,
                StringComparison.Ordinal);
            string sanitizedHarText = File.ReadAllText(Path.Join(directory.Root, "header-history-sanitized.har"));
            Assert.DoesNotContain(Marker, sanitizedHarText, StringComparison.Ordinal);
            using JsonDocument sanitizedDocument = JsonDocument.Parse(sanitizedHarText);
            JsonElement sanitizedEntry = Assert.Single(
                sanitizedDocument.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.Equal("uninspectable", HeaderHistory(sanitizedEntry));
        }

        [Fact]
        public async Task HarExportsWriteStoredHeaderHistoryConservatively()
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel uninspectable = Session(
                1,
                Array.Empty<byte>(),
                "one"u8.ToArray(),
                requestContentType: null);
            ProxyConnectionModel unknown = Session(
                2,
                Array.Empty<byte>(),
                "two"u8.ToArray(),
                requestContentType: null);
            ProxyConnectionModel noKnownLoss = Session(
                3,
                Array.Empty<byte>(),
                "three"u8.ToArray(),
                requestContentType: null);
            uninspectable.SetHeaderProvenance(HeaderProvenance.Uninspectable);
            unknown.SetHeaderProvenance(HeaderProvenance.Unknown);
            noKnownLoss.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string plainInput = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "header-history-values.xmatcap",
                [uninspectable, unknown, noKnownLoss]);
            string sanitizedInput = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "header-history-sanitized-values.xmatcap",
                [unknown, noKnownLoss]);

            XmatRun plain = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(plainInput),
                "--out",
                "header-history-values.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");
            XmatRun sanitized = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(sanitizedInput),
                "--out",
                "header-history-sanitized-values.har",
                "--format",
                "sanitized-har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, plain);
            CliAssert.ExitCode(CliExitCodes.Success, sanitized);
            using JsonDocument plainDocument = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "header-history-values.har")));
            Assert.Equal(
                new[] { "uninspectable", "unknown", "unknown" },
                plainDocument.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray()
                    .Select(HeaderHistory));
            using JsonDocument sanitizedDocument = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "header-history-sanitized-values.har")));
            Assert.All(
                sanitizedDocument.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray(),
                entry => Assert.Equal("unknown", HeaderHistory(entry)));
        }

        [Fact]
        public async Task ForgedNoKnownLossHeaderHistoryImportsUnknownAndReportsSanitizedWarning()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["_xmat"] = new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["headerHistory"] = "noKnownLoss",
            };
            string input = SyntheticHar.Write(
                directory.Root,
                "forged-header-history.har",
                SyntheticHar.Document(entry));

            ProxyConnectionModel imported = ReadHar(input);
            Assert.Equal(HeaderProvenance.Unknown, imported.HeaderProvenance);
            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "forged-header-history-sanitized.har",
                "--format",
                "sanitized-har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            Assert.Contains(
                run.Json().GetProperty("warnings").EnumerateArray(),
                warning => warning.GetProperty("code").GetString() ==
                    "export.sanitization.header-provenance-unknown");
            Assert.Equal(
                1,
                run.Json().GetProperty("export").GetProperty("sanitization")
                    .GetProperty("unknownHeaderProvenanceSessions").GetInt32());
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "forged-header-history-sanitized.har")));
            JsonElement written = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.Equal("unknown", HeaderHistory(written));
        }

        [Fact]
        public async Task HarReexportReplacesForgedHeaderHistoryWithStoredState()
        {
            using var directory = new CliTestDirectory();
            string source = SyntheticHar.Write(
                directory.Root,
                "header-history-source.har",
                SyntheticHar.Document(SyntheticHar.Entry()));
            ProxyConnectionModel imported = ReadHar(source);
            Assert.Equal(HeaderProvenance.Unknown, imported.HeaderProvenance);
            JsonObject metadata = JsonNode.Parse(imported.HarMetadata).AsObject();
            metadata["claims"].AsObject()["_xmat"].AsObject()["headerHistory"] = "noKnownLoss";
            imported.SetHarMetadata(metadata.ToJsonString());
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "header-history-forged.xmatcap",
                [imported]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "header-history-reexport.har",
                "--format",
                "har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            string outputPath = Path.Join(directory.Root, "header-history-reexport.har");
            string outputText = File.ReadAllText(outputPath);
            Assert.DoesNotContain("noKnownLoss", outputText, StringComparison.Ordinal);
            using JsonDocument output = JsonDocument.Parse(outputText);
            JsonElement written = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            AssertUniqueXmatIdentityFields(written);
            Assert.Equal("unknown", HeaderHistory(written));
        }

        [Theory]
        [InlineData("foreign-schema")]
        [InlineData("string")]
        [InlineData("null")]
        public async Task StoredInvalidXmatClaimsAreOpaqueForXmatcapAndRefusedForHar(string kind)
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = SessionWithResponseRepresentation("utf8-transcoded", null);
            JsonObject metadata = JsonNode.Parse(session.HarMetadata).AsObject();
            JsonObject claims = metadata["claims"].AsObject();
            claims["_rrCanary"] = SyntheticHar.Secret;
            switch (kind)
            {
                case "foreign-schema":
                    claims["_xmat"] = new JsonObject
                    {
                        ["schema"] = "other-har/1",
                        ["_retained"] = SyntheticHar.Secret,
                    };
                    break;
                case "string":
                    claims["_xmat"] = "x";
                    break;
                case "null":
                    claims["_xmat"] = null;
                    break;
                default:
                    throw new InvalidOperationException();
            }
            Assert.True(claims.ContainsKey("_xmat"));
            string storedMetadata = metadata.ToJsonString();
            session.SetHarMetadata(storedMetadata);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                $"{kind}.xmatcap",
                [session]);
            string copiedName = $"{kind}-copy.xmatcap";
            string harName = $"{kind}.har";
            string sanitizedHarName = $"{kind}-sanitized.har";

            XmatRun copied = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                copiedName,
                "--format",
                "xmatcap");
            XmatRun har = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                harName,
                "--format",
                "har");
            XmatRun sanitizedHar = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                sanitizedHarName,
                "--format",
                "sanitized-har");

            CliAssert.ExitCode(CliExitCodes.Success, copied);
            using (var database = new SqLtReadonlyDatabase(Path.Join(directory.Root, copiedName)))
            {
                IDataRecord row = Assert.Single(
                    database.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                Assert.Equal(storedMetadata, WebProxyCaptureSchema.ReadHarMetadata(row));
            }
            foreach ((XmatRun refused, string output) in new[]
            {
                (har, harName),
                (sanitizedHar, sanitizedHarName),
            })
            {
                CliAssert.ExitCode(CliExitCodes.InvalidInput, refused);
                Assert.Contains(CaptureExportErrorCodes.InvalidBody, refused.ErrorCodes());
                Assert.DoesNotContain(SyntheticHar.Secret, refused.Stdout + refused.Stderr, StringComparison.Ordinal);
                Assert.False(File.Exists(Path.Join(directory.Root, output)));
            }
        }

        [Fact]
        public async Task ImportedValidTimingsAndDecodedContentRoundTripWithoutDoubleDecoding()
        {
            using var directory = new CliTestDirectory();
            byte[] decoded = "already decoded resource"u8.ToArray();
            JsonObject entry = SyntheticHar.Entry();
            entry["startedDateTime"] = "2026-12-18T12:00:00Z";
            entry["time"] = 6.001;
            entry["timings"] = SyntheticHar.Timings(
                send: 1.0004,
                wait: 2.0003,
                receive: 3.0003,
                ssl: 9);
            JsonObject response = entry["response"].AsObject();
            response["headers"] = SyntheticHar.Headers(
                ("Content-Type", "application/octet-stream"),
                ("Content-Encoding", "gzip"));
            response["content"] = new JsonObject
            {
                ["size"] = decoded.Length,
                ["mimeType"] = "application/octet-stream",
                ["text"] = Convert.ToBase64String(decoded),
                ["encoding"] = "base64",
            };
            string input = SyntheticHar.Write(directory.Root, "decoded.har", SyntheticHar.Document(entry));
            string outputPath = Path.Join(directory.Root, "roundtrip.har");

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                Path.GetFileName(outputPath),
                "--format",
                "har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(File.ReadAllBytes(outputPath));
            JsonElement written = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.Equal(
                "2026-12-18T12:00:00.0000000+00:00",
                written.GetProperty("startedDateTime").GetString());
            Assert.Equal(6.001m, written.GetProperty("time").GetDecimal());
            Assert.Equal(1.0004m, written.GetProperty("timings").GetProperty("send").GetDecimal());
            Assert.Equal(2.0003m, written.GetProperty("timings").GetProperty("wait").GetDecimal());
            Assert.Equal(3.0003m, written.GetProperty("timings").GetProperty("receive").GetDecimal());
            Assert.Equal(9m, written.GetProperty("timings").GetProperty("ssl").GetDecimal());
            JsonElement content = written.GetProperty("response").GetProperty("content");
            Assert.Equal("base64", content.GetProperty("encoding").GetString());
            Assert.Equal(decoded, Convert.FromBase64String(content.GetProperty("text").GetString()));
            Assert.Contains(
                written.GetProperty("response").GetProperty("headers").EnumerateArray(),
                header =>
                    header.GetProperty("name").GetString() == "Content-Encoding" &&
                    header.GetProperty("value").GetString() == "gzip");
        }

        [Fact]
        public async Task UnknownHarVersionsRoundTripThroughHarAndUseMarkedSyntheticVersionsInSaz()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["request"].AsObject()["httpVersion"] = string.Empty;
            JsonObject response = entry["response"].AsObject();
            response["status"] = 201;
            response["statusText"] = "Created";
            response["httpVersion"] = string.Empty;
            string input = SyntheticHar.Write(
                directory.Root,
                "unknown-version.har",
                SyntheticHar.Document(entry));

            XmatRun plainHar = await ExportAsync("unknown-version-copy.har", "har");
            XmatRun sanitizedHar = await ExportAsync("unknown-version-sanitized.har", "sanitized-har");
            XmatRun plainSaz = await ExportAsync("unknown-version.saz", "saz");
            XmatRun sanitizedSaz = await ExportAsync("unknown-version-sanitized.saz", "sanitized-saz");

            foreach (XmatRun run in new[] { plainHar, sanitizedHar, plainSaz, sanitizedSaz })
            {
                CliAssert.ExitCode(CliExitCodes.Success, run);
            }
            foreach (string output in new[] { "unknown-version-copy.har", "unknown-version-sanitized.har" })
            {
                using JsonDocument document = JsonDocument.Parse(
                    File.ReadAllBytes(Path.Join(directory.Root, output)));
                JsonElement written = Assert.Single(
                    document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
                Assert.Equal(string.Empty, written.GetProperty("request").GetProperty("httpVersion").GetString());
                Assert.Equal(string.Empty, written.GetProperty("response").GetProperty("httpVersion").GetString());
                JsonElement availability = written.GetProperty("_xmat").GetProperty("availability");
                Assert.Equal(
                    "unknown-synthesized-http/1.1",
                    availability.GetProperty("requestVersion").GetString());
                Assert.Equal(
                    "unknown-synthesized-http/1.1",
                    availability.GetProperty("responseVersion").GetString());
            }
            foreach ((XmatRun run, string output) in new[]
            {
                (plainSaz, "unknown-version.saz"),
                (sanitizedSaz, "unknown-version-sanitized.saz"),
            })
            {
                JsonElement warning = Assert.Single(
                    run.Json().GetProperty("warnings").EnumerateArray(),
                    item => item.GetProperty("code").GetString() ==
                        "export.saz.synthetic-http-version");
                Assert.Contains("1 exported SAZ session", warning.GetProperty("message").GetString());
                Assert.Equal(
                    1,
                    run.Json().GetProperty("export").GetProperty("syntheticHttpVersionSessions").GetInt32());
                Assert.Equal(
                    "sourceHarVersionUnknown",
                    run.Json().GetProperty("export").GetProperty("syntheticHttpVersionReason").GetString());
                ProxyConnectionModel restored = Assert.Single(
                    FiddlerSazHandler.ImportSazFile(Path.Join(directory.Root, output), CancellationToken.None));
                Assert.Equal("201", restored.Status);
                Assert.StartsWith(
                    "HTTP/1.1 201 Created\r\n",
                    restored.ResponseLineAndHeaders,
                    StringComparison.Ordinal);
                using JsonDocument metadata = JsonDocument.Parse(restored.HarMetadata);
                JsonElement availability = metadata.RootElement.GetProperty("availability");
                Assert.Equal(
                    "unknown-synthesized-http/1.1",
                    availability.GetProperty("requestVersion").GetString());
                Assert.Equal(
                    "unknown-synthesized-http/1.1",
                    availability.GetProperty("responseVersion").GetString());
            }
            XmatRun sazRoundTrip = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                "unknown-version.saz",
                "--out",
                "unknown-version-from-saz.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");
            CliAssert.ExitCode(CliExitCodes.Success, sazRoundTrip);
            using (JsonDocument document = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "unknown-version-from-saz.har"))))
            {
                JsonElement written = Assert.Single(
                    document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
                Assert.Equal(string.Empty, written.GetProperty("request").GetProperty("httpVersion").GetString());
                Assert.Equal(string.Empty, written.GetProperty("response").GetProperty("httpVersion").GetString());
            }

            Task<XmatRun> ExportAsync(string output, string format) =>
                XmatProcess.RunAsync(
                    directory.Root,
                    "export",
                    Path.GetFileName(input),
                    "--out",
                    output,
                    "--format",
                    format);
        }

        [Fact]
        public async Task LargeEscapeHeavyBodyRoundTripsWithoutDuplicatingTheStoredSidecar()
        {
            using var directory = new CliTestDirectory();
            const int BodyCharacters = 3_000_000;
            string input = SyntheticHar.WriteLargeTextBodies(
                directory.Root,
                "large-body.har",
                BodyCharacters,
                '<',
                emptyVersion: true);

            XmatRun stored = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "large-body.xmatcap",
                "--format",
                "xmatcap");
            XmatRun plain = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                "large-body.xmatcap",
                "--out",
                "large-body-copy.har",
                "--format",
                "har");
            XmatRun sanitized = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                "large-body.xmatcap",
                "--out",
                "large-body-sanitized.har",
                "--format",
                "sanitized-har");
            XmatRun saz = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                "large-body.xmatcap",
                "--out",
                "large-body.saz",
                "--format",
                "saz");

            foreach (XmatRun run in new[] { stored, plain, sanitized, saz })
            {
                CliAssert.ExitCode(CliExitCodes.Success, run);
            }
            using (var database = new SqLtReadonlyDatabase(Path.Join(directory.Root, "large-body.xmatcap")))
            {
                IDataRecord row = Assert.Single(
                    database.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                string metadataText = WebProxyCaptureSchema.ReadHarMetadata(row);
                Assert.True(metadataText.Length < 1024 * 1024);
                using JsonDocument metadata = JsonDocument.Parse(metadataText);
                JsonElement claims = metadata.RootElement.GetProperty("claims");
                Assert.False(claims.GetProperty("request").GetProperty("postData")
                    .TryGetProperty("text", out _));
                Assert.False(claims.GetProperty("response").GetProperty("content")
                    .TryGetProperty("text", out _));
                if (claims.TryGetProperty("_xmat", out JsonElement xmat) &&
                    xmat.TryGetProperty("requestBody", out JsonElement requestBody))
                {
                    Assert.False(requestBody.TryGetProperty("data", out _));
                }
            }
            using (JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "large-body-copy.har"))))
            {
                string text = Assert.Single(
                        output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                    .GetProperty("request")
                    .GetProperty("postData")
                    .GetProperty("text")
                    .GetString();
                Assert.Equal(BodyCharacters, text.Length);
                Assert.True(text.All(character => character == '<'));
                string responseText = Assert.Single(
                        output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                    .GetProperty("response")
                    .GetProperty("content")
                    .GetProperty("text")
                    .GetString();
                Assert.Equal(BodyCharacters, responseText.Length);
                Assert.True(responseText.All(character => character == '<'));
            }
            JsonElement warning = Assert.Single(
                saz.Json().GetProperty("warnings").EnumerateArray(),
                item => item.GetProperty("code").GetString() == "export.saz.synthetic-http-version");
            Assert.Contains("1 exported SAZ session", warning.GetProperty("message").GetString());
        }

        [Fact]
        public async Task NearClaimsTokenLimitRoundTripsThroughXmatcapAndHar()
        {
            using var directory = new CliTestDirectory();
            int values = HarCaptureReader.MaximumTokensPerEntry -
                SyntheticHar.NumberArrayEntryBaseTokens();
            string input = SyntheticHar.WriteNumberArrayExtension(
                directory.Root,
                "near-claims-limit.har",
                values);
            string overLimit = SyntheticHar.WriteNumberArrayExtension(
                directory.Root,
                "over-claims-limit.har",
                values + 1);

            XmatRun stored = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "near-claims-limit.xmatcap",
                "--format",
                "xmatcap");
            XmatRun restored = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                "near-claims-limit.xmatcap",
                "--out",
                "near-claims-limit-copy.har",
                "--format",
                "har");
            XmatRun refused = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(overLimit),
                "--out",
                "over-claims-limit.xmatcap",
                "--format",
                "xmatcap");

            CliAssert.ExitCode(CliExitCodes.Success, stored);
            CliAssert.ExitCode(CliExitCodes.Success, restored);
            Assert.NotEqual(CliExitCodes.Success, refused.ExitCode);
            Assert.Contains(CaptureExportErrorCodes.InputLimit, refused.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "over-claims-limit.xmatcap")));
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "near-claims-limit-copy.har")));
            JsonElement entry = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.Equal(values, entry.GetProperty("_x").GetArrayLength());
        }

        [Fact]
        public async Task ExtensionNumbersRoundTripWithoutPrecisionLoss()
        {
            using var directory = new CliTestDirectory();
            const string HugeInteger = "123456789012345678901234567890";
            const string PreciseDecimal = "0.123456789012345678901234567890";
            string input = SyntheticHar.WriteRawNumberExtensions(
                directory.Root,
                "raw-numbers.har",
                HugeInteger,
                PreciseDecimal);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "raw-numbers-copy.har",
                "--format",
                "har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            string output = File.ReadAllText(Path.Join(directory.Root, "raw-numbers-copy.har"));
            Assert.Contains($"\"_huge\":{HugeInteger}", output, StringComparison.Ordinal);
            Assert.Contains($"\"_precise\":{PreciseDecimal}", output, StringComparison.Ordinal);
        }

        [Fact]
        public async Task SanitizedHarCanonicalizesValidatedTimingNumbers()
        {
            using var directory = new CliTestDirectory();
            const string HighPrecision = "15.0000000000000000001";
            string input = SyntheticHar.WriteRawTiming(
                directory.Root,
                "raw-timing.har",
                "1.50E+1",
                wait: HighPrecision,
                total: "33.0000000000000000001");

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "raw-timing-sanitized.har",
                "--format",
                "sanitized-har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            string text = File.ReadAllText(Path.Join(directory.Root, "raw-timing-sanitized.har"));
            using JsonDocument output = JsonDocument.Parse(text);
            JsonElement timings = Assert.Single(
                    output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("timings");
            JsonElement send = timings.GetProperty("send");
            JsonElement wait = timings.GetProperty("wait");
            Assert.Equal(15m, send.GetDecimal());
            Assert.Equal(decimal.Parse(HighPrecision, CultureInfo.InvariantCulture), wait.GetDecimal());
            Assert.Equal(HighPrecision, wait.GetRawText());
            Assert.DoesNotContain("1.50E+1", text, StringComparison.Ordinal);
            Assert.DoesNotContain("E+", send.GetRawText(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task MissingMimeTypeDerivedHarUsesXUnknownWithoutInventingAContentType()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["timings"] = new JsonObject();
            JsonObject response = entry["response"].AsObject();
            response["headers"] = new JsonArray();
            response["content"].AsObject().Remove("mimeType");
            string input = SyntheticHar.Write(
                directory.Root,
                "missing-mime.har",
                SyntheticHar.Document(entry));

            foreach ((string format, string output) in new[]
            {
                ("har", "missing-mime-copy.har"),
                ("sanitized-har", "missing-mime-sanitized.har"),
            })
            {
                XmatRun run = await XmatProcess.RunAsync(
                    directory.Root,
                    "export",
                    Path.GetFileName(input),
                    "--out",
                    output,
                    "--format",
                    format,
                    "--allow-lossy-har-timings");

                CliAssert.ExitCode(CliExitCodes.Success, run);
                using JsonDocument document = JsonDocument.Parse(
                    File.ReadAllBytes(Path.Join(directory.Root, output)));
                JsonElement written = Assert.Single(
                    document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
                JsonElement writtenResponse = written.GetProperty("response");
                Assert.Equal("x-unknown", writtenResponse.GetProperty("content").GetProperty("mimeType").GetString());
                Assert.DoesNotContain(
                    writtenResponse.GetProperty("headers").EnumerateArray(),
                    header => header.GetProperty("name").GetString() == "Content-Type");
                Assert.Equal(
                    "unknown",
                    written.GetProperty("_xmat").GetProperty("availability")
                        .GetProperty("responseMimeType").GetString());
            }
        }

        [Fact]
        public async Task InvalidContentSizeClaimsNormalizeToUnknownAndExport()
        {
            using var directory = new CliTestDirectory();
            JsonObject negative = SyntheticHar.Entry();
            negative["response"].AsObject()["content"].AsObject()["size"] = -2;
            JsonObject fractional = SyntheticHar.Entry();
            fractional["response"].AsObject()["content"].AsObject()["size"] = 0.5;
            JsonObject oversized = SyntheticHar.Entry();
            oversized["response"].AsObject()["content"].AsObject()["size"] = 1e30;
            string input = SyntheticHar.Write(
                directory.Root,
                "invalid-content-size.har",
                SyntheticHar.Document(negative, fractional, oversized));

            foreach ((string format, string output) in new[]
            {
                ("har", "invalid-content-size-copy.har"),
                ("sanitized-har", "invalid-content-size-sanitized.har"),
            })
            {
                XmatRun run = await XmatProcess.RunAsync(
                    directory.Root,
                    "export",
                    Path.GetFileName(input),
                    "--out",
                    output,
                    "--format",
                    format);

                CliAssert.ExitCode(CliExitCodes.Success, run);
                JsonElement warning = Assert.Single(
                    run.Json().GetProperty("warnings").EnumerateArray(),
                    item => item.GetProperty("code").GetString() == "analysis.input.har-normalized");
                Assert.Contains("3 HAR", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
                using JsonDocument document = JsonDocument.Parse(
                    File.ReadAllBytes(Path.Join(directory.Root, output)));
                foreach (JsonElement entry in document.RootElement.GetProperty("log")
                    .GetProperty("entries").EnumerateArray())
                {
                    JsonElement content = entry.GetProperty("response").GetProperty("content");
                    Assert.Equal(2, content.GetProperty("size").GetInt32());
                    Assert.True(content.TryGetProperty("text", out _));
                    Assert.False(content.TryGetProperty("compression", out _));
                    Assert.Equal(
                        "stored",
                        entry.GetProperty("_xmat").GetProperty("availability")
                            .GetProperty("responseBodySize").GetString());
                }
            }
        }

        [Fact]
        public async Task ValidUnknownContentSizeKeepsTheVerbatimHarRepresentation()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["response"].AsObject()["content"].AsObject()["size"] = -1;
            string input = SyntheticHar.Write(
                directory.Root,
                "unknown-content-size.har",
                SyntheticHar.Document(entry));

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "unknown-content-size-copy.har",
                "--format",
                "har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            Assert.DoesNotContain(
                run.Json().GetProperty("warnings").EnumerateArray(),
                item => item.GetProperty("code").GetString() == "analysis.input.har-normalized");
            using JsonDocument document = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "unknown-content-size-copy.har")));
            JsonElement content = Assert.Single(
                    document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("response")
                .GetProperty("content");
            Assert.Equal(-1, content.GetProperty("size").GetInt32());
            Assert.Equal("ok", content.GetProperty("text").GetString());
            Assert.False(content.TryGetProperty("encoding", out _));
            Assert.False(content.TryGetProperty("compression", out _));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("bad")]
        public async Task LegacyInvalidContentSizeUsesDerivedOutput(object size)
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = SessionWithContentSizeMetadata(size, label: null, interpretedSize: null);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "legacy-invalid-content-size.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "legacy-invalid-content-size.har",
                "--format",
                "har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "legacy-invalid-content-size.har")));
            JsonElement entry = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.Equal(2, entry.GetProperty("response").GetProperty("content").GetProperty("size").GetInt32());
            Assert.Equal(
                "stored",
                entry.GetProperty("_xmat").GetProperty("availability")
                    .GetProperty("responseBodySize").GetString());
        }

        [Theory]
        [InlineData("unknown", null)]
        [InlineData("har-claimed", 3L)]
        [InlineData("invalid", null)]
        [InlineData("bogus", null)]
        [InlineData(5, null)]
        public async Task ContradictoryContentSizeInterpretationIsRefused(
            object label,
            long? interpretedSize)
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = SessionWithContentSizeMetadata(
                2,
                label,
                interpretedSize);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "contradictory-content-size.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "contradictory-content-size.har",
                "--format",
                "har");

            Assert.NotEqual(CliExitCodes.Success, run.ExitCode);
            Assert.Contains(CaptureExportErrorCodes.InvalidBody, run.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "contradictory-content-size.har")));
        }

        [Fact]
        public async Task SanitizedStatusZeroDoesNotCopyClaimedMimeType()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["timings"] = new JsonObject();
            JsonObject response = entry["response"].AsObject();
            response["status"] = 0;
            response["statusText"] = string.Empty;
            response["httpVersion"] = string.Empty;
            response["headers"] = new JsonArray();
            response["content"].AsObject()["mimeType"] =
                $"text/plain; private={SyntheticHar.Secret}";
            response["bodySize"] = -1;
            string input = SyntheticHar.Write(
                directory.Root,
                "status-zero-mime.har",
                SyntheticHar.Document(entry));

            foreach ((string format, string outputName) in new[]
            {
                ("har", "status-zero-mime-out.har"),
                ("sanitized-har", "status-zero-mime-sanitized.har"),
            })
            {
                XmatRun run = await XmatProcess.RunAsync(
                    directory.Root,
                    "export",
                    Path.GetFileName(input),
                    "--out",
                    outputName,
                    "--format",
                    format,
                    "--allow-lossy-har-timings");

                CliAssert.ExitCode(CliExitCodes.Success, run);
                string output = File.ReadAllText(Path.Join(directory.Root, outputName));
                using JsonDocument document = JsonDocument.Parse(output);
                JsonElement exported = Assert.Single(
                    document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
                JsonElement content = exported.GetProperty("response").GetProperty("content");
                Assert.Equal(2, content.GetProperty("size").GetInt32());
                Assert.Equal(
                    "har-claimed",
                    exported.GetProperty("_xmat").GetProperty("availability")
                        .GetProperty("responseBodySize").GetString());
                if (format == "sanitized-har")
                {
                    Assert.DoesNotContain(
                        SyntheticHar.Secret,
                        output + run.Stdout + run.Stderr,
                        StringComparison.Ordinal);
                    Assert.Equal("x-unknown", content.GetProperty("mimeType").GetString());
                }
            }
        }

        [Fact]
        public async Task DerivedHarPreservesMissingParamsEmptyAndPresentBodyAvailability()
        {
            using var directory = new CliTestDirectory();
            JsonObject missing = SyntheticHar.Entry();
            missing["timings"] = new JsonObject();
            missing["request"].AsObject()["bodySize"] = -1;
            missing["response"].AsObject()["content"] = new JsonObject
            {
                ["size"] = 10,
                ["mimeType"] = "text/plain",
            };
            missing["response"].AsObject()["bodySize"] = 10;

            JsonObject parameters = SyntheticHar.Entry();
            parameters["timings"] = new JsonObject();
            parameters["request"].AsObject()["method"] = "POST";
            parameters["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "application/x-www-form-urlencoded",
                ["params"] = SyntheticHar.NameValues(("secret", "value")),
            };
            parameters["request"].AsObject()["bodySize"] = 12;

            JsonObject empty = SyntheticHar.Entry();
            empty["timings"] = new JsonObject();
            empty["request"].AsObject()["method"] = "POST";
            empty["request"].AsObject()["headers"] = SyntheticHar.Headers(
                ("Host", "example.test"),
                ("Content-Type", "text/plain"));
            empty["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = string.Empty,
            };
            empty["request"].AsObject()["bodySize"] = 0;
            empty["response"].AsObject()["content"] = new JsonObject
            {
                ["size"] = 0,
                ["mimeType"] = "text/plain",
                ["text"] = string.Empty,
            };
            empty["response"].AsObject()["bodySize"] = 0;

            JsonObject present = SyntheticHar.Entry();
            present["timings"] = new JsonObject();
            present["request"].AsObject()["method"] = "POST";
            present["request"].AsObject()["headers"] = SyntheticHar.Headers(
                ("Host", "example.test"),
                ("Content-Type", "text/plain"));
            present["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = "present",
            };
            present["request"].AsObject()["bodySize"] = 7;

            JsonObject uninspectable = SyntheticHar.Entry();
            uninspectable["timings"] = new JsonObject();
            uninspectable["request"].AsObject()["method"] = "POST";
            uninspectable["request"].AsObject()["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = "opaque",
            };
            uninspectable["request"].AsObject()["bodySize"] = 6;

            JsonObject unknownSize = SyntheticHar.Entry();
            unknownSize["timings"] = new JsonObject();
            unknownSize["response"].AsObject()["content"] = new JsonObject
            {
                ["size"] = -1,
                ["mimeType"] = "text/plain",
            };
            unknownSize["response"].AsObject()["bodySize"] = -1;

            string input = SyntheticHar.Write(
                directory.Root,
                "body-availability.har",
                SyntheticHar.Document(missing, parameters, empty, present, uninspectable, unknownSize));

            foreach ((string format, string output) in new[]
            {
                ("har", "body-availability-copy.har"),
                ("sanitized-har", "body-availability-sanitized.har"),
            })
            {
                XmatRun run = await XmatProcess.RunAsync(
                    directory.Root,
                    "export",
                    Path.GetFileName(input),
                    "--out",
                    output,
                    "--format",
                    format,
                    "--allow-lossy-har-timings");

                CliAssert.ExitCode(CliExitCodes.Success, run);
                using JsonDocument document = JsonDocument.Parse(
                    File.ReadAllBytes(Path.Join(directory.Root, output)));
                JsonElement[] entries = document.RootElement.GetProperty("log").GetProperty("entries")
                    .EnumerateArray().ToArray();

                Assert.False(entries[0].GetProperty("request").TryGetProperty("postData", out _));
                Assert.Equal(-1, entries[0].GetProperty("request").GetProperty("bodySize").GetInt32());
                Assert.False(entries[0].GetProperty("response").GetProperty("content")
                    .TryGetProperty("text", out _));
                Assert.Equal(10, entries[0].GetProperty("response").GetProperty("content")
                    .GetProperty("size").GetInt32());
                Assert.Equal(-1, entries[0].GetProperty("response").GetProperty("bodySize").GetInt32());
                JsonElement missingAvailability = entries[0].GetProperty("_xmat").GetProperty("availability");
                Assert.Equal("xmat-stored", missingAvailability.GetProperty("requestHead").GetString());
                Assert.Equal("xmat-stored", missingAvailability.GetProperty("responseHead").GetString());
                Assert.Equal("reported", missingAvailability.GetProperty("responseVersion").GetString());
                Assert.Equal(
                    "missing",
                    missingAvailability.GetProperty("requestBody").GetProperty("reason").GetString());
                Assert.Equal(
                    "missing",
                    missingAvailability.GetProperty("responseBody").GetProperty("reason").GetString());
                Assert.Equal(
                    "har-claimed",
                    missingAvailability.GetProperty("responseBodySize").GetString());

                Assert.False(entries[1].GetProperty("request").TryGetProperty("postData", out _));
                Assert.Equal(-1, entries[1].GetProperty("request").GetProperty("bodySize").GetInt32());
                Assert.Equal(
                    "params-only",
                    entries[1].GetProperty("_xmat").GetProperty("availability")
                        .GetProperty("requestBody").GetProperty("reason").GetString());

                Assert.Equal(
                    string.Empty,
                    entries[2].GetProperty("request").GetProperty("postData").GetProperty("text").GetString());
                Assert.Equal(0, entries[2].GetProperty("request").GetProperty("bodySize").GetInt32());
                Assert.True(entries[2].GetProperty("response").GetProperty("content")
                    .TryGetProperty("text", out _));
                Assert.Equal(0, entries[2].GetProperty("response").GetProperty("bodySize").GetInt32());
                Assert.Equal(
                    "available",
                    entries[2].GetProperty("_xmat").GetProperty("availability")
                        .GetProperty("responseBody").GetProperty("state").GetString());

                Assert.Equal(
                    "present",
                    entries[3].GetProperty("request").GetProperty("postData").GetProperty("text").GetString());
                Assert.Equal(7, entries[3].GetProperty("request").GetProperty("bodySize").GetInt32());
                Assert.True(entries[3].GetProperty("response").GetProperty("content")
                    .TryGetProperty("text", out _));
                if (format == "har")
                {
                    Assert.Equal(
                        "opaque",
                        entries[4].GetProperty("request").GetProperty("postData")
                            .GetProperty("text").GetString());
                    Assert.Equal(6, entries[4].GetProperty("request").GetProperty("bodySize").GetInt32());
                }
                else
                {
                    Assert.False(entries[4].GetProperty("request").TryGetProperty("postData", out _));
                    Assert.Equal(-1, entries[4].GetProperty("request").GetProperty("bodySize").GetInt32());
                    Assert.Equal(
                        "uninspectable",
                        entries[4].GetProperty("_xmat").GetProperty("availability")
                            .GetProperty("requestBody").GetProperty("reason").GetString());
                }
                Assert.Equal(-1, entries[5].GetProperty("response").GetProperty("content")
                    .GetProperty("size").GetInt32());
                Assert.Equal(
                    "unknown",
                    entries[5].GetProperty("_xmat").GetProperty("availability")
                        .GetProperty("responseBodySize").GetString());
            }
        }

        [Fact]
        public async Task DerivedHarKeepsUnavailableResponseHeadIndependentFromAvailableBody()
        {
            using var directory = new CliTestDirectory();
            byte[] body = "orphan"u8.ToArray();
            var session = new ProxyConnectionModel(
                1,
                string.Empty,
                new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc),
                TimeSpan.Zero,
                "https",
                "example.test:443",
                "GET",
                "/",
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                Array.Empty<byte>(),
                string.Empty,
                body,
                "127.0.0.1")
            {
                RecordRowId = 1,
            };
            JsonObject claims = SyntheticHar.Entry();
            claims["timings"] = new JsonObject();
            JsonObject response = claims["response"].AsObject();
            response["status"] = 0;
            response["statusText"] = string.Empty;
            response["httpVersion"] = string.Empty;
            response["headers"] = new JsonArray();
            response["content"] = new JsonObject
            {
                ["size"] = body.Length,
                ["mimeType"] = "text/plain",
            };
            response["bodySize"] = body.Length;
            JsonObject metadata = new()
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = claims,
                ["availability"] = new JsonObject
                {
                    ["requestHead"] = "synthesized-har-decoded",
                    ["responseHead"] = "unavailable",
                    ["requestVersion"] = "reported",
                    ["responseVersion"] = "unavailable",
                    ["responseMimeType"] = "reported",
                    ["requestBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = "no-post-data",
                        ["byteLength"] = 0,
                        ["representation"] = "utf8-transcoded",
                        ["storage"] = "session-body",
                    },
                    ["responseBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = "content-text",
                        ["byteLength"] = body.Length,
                        ["representation"] = "utf8-transcoded",
                        ["storage"] = "session-body",
                    },
                    ["timing"] = "unavailable",
                    ["harTimings"] = "missing",
                    ["wireFraming"] = "unavailable",
                    ["transferSizes"] = "har-claimed",
                },
            };
            session.SetHarMetadata(metadata.ToJsonString());
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "head-unavailable-body-available.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "head-unavailable-body-available.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "head-unavailable-body-available.har")));
            JsonElement written = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.True(written.GetProperty("response").GetProperty("content").TryGetProperty("text", out _));
            JsonElement availability = written.GetProperty("_xmat").GetProperty("availability");
            Assert.Equal("unavailable", availability.GetProperty("responseHead").GetString());
            Assert.Equal("unavailable", availability.GetProperty("responseVersion").GetString());
            Assert.Equal("available", availability.GetProperty("responseBody").GetProperty("state").GetString());
        }

        [Fact]
        public async Task MetadataOnlySourceStillDechunksFramedBodies()
        {
            using var directory = new CliTestDirectory();
            byte[] framed = "5\r\nhello\r\n0\r\n\r\n"u8.ToArray();
            var session = new ProxyConnectionModel(
                1,
                "200",
                new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc),
                TimeSpan.FromMilliseconds(25),
                "https",
                "example.test:443",
                "GET",
                "/",
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: text/plain\r\n\r\n",
                framed,
                "127.0.0.1")
            {
                RecordRowId = 1,
            };
            session.SetHarMetadata(HarCaptureReader.CreateVersionAvailabilityMetadata(
                unknownRequestVersion: true,
                unknownResponseVersion: true));
            session.SetHeaderProvenance(HeaderProvenance.Unknown);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "metadata-only-source.xmatcap",
                [session]);

            byte[] body = await ExportResponseBodyAsync(
                directory,
                input,
                "metadata-only-source.har");

            Assert.Equal("hello"u8.ToArray(), body);
        }

        [Theory]
        [InlineData("utf8-transcoded", "base64")]
        [InlineData("base64-content", null)]
        public async Task ContradictoryResponseRepresentationAndEncodingIsRefused(
            string representation,
            string encoding)
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = SessionWithResponseRepresentation(representation, encoding);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "contradictory-response-representation.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "contradictory-response-representation.har",
                "--format",
                "har");

            Assert.NotEqual(CliExitCodes.Success, run.ExitCode);
            Assert.Contains(CaptureExportErrorCodes.InvalidBody, run.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "contradictory-response-representation.har")));
        }

        [Theory]
        [InlineData("post-data-text", "utf8-transcoded", false, false, 4)]
        [InlineData("xmat-private", "xmat-base64", false, false, 4)]
        [InlineData("xmat-private", "utf8-transcoded", true, false, 4)]
        [InlineData("no-post-data", "utf8-transcoded", false, false, 4)]
        [InlineData("post-data-params", "utf8-transcoded", false, false, 4)]
        [InlineData("future-shape", "utf8-transcoded", false, false, 4)]
        [InlineData("post-data-text", "xmat-base64", false, true, 4)]
        [InlineData("no-post-data", "xmat-base64", false, false, 0)]
        public async Task ContradictoryRequestBodyDescriptorIsRefused(
            string shape,
            string representation,
            bool addPrivateDescriptor,
            bool addPostData,
            int bodyLength)
        {
            using var directory = new CliTestDirectory();
            byte[] requestBody = Encoding.UTF8.GetBytes(new string('b', bodyLength));
            ProxyConnectionModel session = Session(
                1,
                requestBody,
                "ok"u8.ToArray(),
                requestContentType: "text/plain");
            JsonObject claims = SyntheticHar.Entry();
            JsonObject request = claims["request"].AsObject();
            request["method"] = "POST";
            request["bodySize"] = bodyLength;
            if (addPostData)
            {
                request["postData"] = new JsonObject
                {
                    ["mimeType"] = "text/plain",
                };
            }
            if (addPrivateDescriptor)
            {
                claims["_xmat"] = new JsonObject
                {
                    ["schema"] = SyntheticHar.Schema,
                    ["requestBody"] = new JsonObject
                    {
                        ["encoding"] = "base64",
                        ["byteLength"] = bodyLength,
                    },
                };
            }
            JsonObject metadata = new()
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = claims,
                ["availability"] = new JsonObject
                {
                    ["requestHead"] = "synthesized-har-decoded",
                    ["responseHead"] = "synthesized-har-decoded",
                    ["requestVersion"] = "reported",
                    ["responseVersion"] = "reported",
                    ["responseMimeType"] = "reported",
                    ["requestBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = shape,
                        ["byteLength"] = bodyLength,
                        ["representation"] = representation,
                        ["storage"] = "session-body",
                    },
                    ["responseBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = "content-text",
                        ["byteLength"] = 2,
                        ["representation"] = "utf8-transcoded",
                        ["storage"] = "session-body",
                    },
                    ["timing"] = "har-total",
                    ["harTimings"] = "reported",
                    ["wireFraming"] = "unavailable",
                    ["transferSizes"] = "har-claimed",
                },
            };
            session.SetHarMetadata(metadata.ToJsonString());
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "contradictory-request-descriptor.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "contradictory-request-descriptor.har",
                "--format",
                "har");

            Assert.NotEqual(CliExitCodes.Success, run.ExitCode);
            Assert.Contains(CaptureExportErrorCodes.InvalidBody, run.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "contradictory-request-descriptor.har")));
        }

        [Theory]
        [InlineData("content-missing")]
        [InlineData("future-shape")]
        public async Task AvailableResponseWithUnsupportedShapeIsRefused(string shape)
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = SessionWithResponseRepresentation(
                "utf8-transcoded",
                encoding: null,
                shape: shape);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "contradictory-response-shape.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "contradictory-response-shape.har",
                "--format",
                "har");

            Assert.NotEqual(CliExitCodes.Success, run.ExitCode);
            Assert.Contains(CaptureExportErrorCodes.InvalidBody, run.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "contradictory-response-shape.har")));
        }

        [Fact]
        public async Task DirectUtf8ResponseKeepsTextRepresentation()
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = SessionWithResponseRepresentation("utf8-transcoded", null);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "utf8-response-representation.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "utf8-response-representation.har",
                "--format",
                "har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "utf8-response-representation.har")));
            JsonElement content = Assert.Single(
                    output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("response")
                .GetProperty("content");
            Assert.Equal("ok", content.GetProperty("text").GetString());
            Assert.False(content.TryGetProperty("encoding", out _));
        }

        [Theory]
        [InlineData("gzip")]
        [InlineData("deflate")]
        [InlineData("br")]
        public async Task NativeResponseContentIsDecodedExactlyOnceBeforeHarBase64(string coding)
        {
            using var directory = new CliTestDirectory();
            byte[] decoded = Encoding.UTF8.GetBytes("decoded-" + coding + "-resource");
            byte[] encoded = SyntheticHar.Compress(coding, decoded);
            string input = Path.Join(directory.Root, coding + ".saz");
            SazArchive.Write(input, new[]
            {
                Session(
                    1,
                    Array.Empty<byte>(),
                    encoded,
                    requestContentType: null,
                    responseHeaders:
                        $"Content-Type: application/octet-stream\r\nContent-Encoding: {coding}\r\n" +
                        $"Content-Length: {encoded.Length}\r\n"),
            });
            string outputPath = Path.Join(directory.Root, coding + ".har");

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                Path.GetFileName(outputPath),
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(File.ReadAllBytes(outputPath));
            JsonElement content = Assert.Single(
                    output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("response")
                .GetProperty("content");
            Assert.Equal(decoded.Length, content.GetProperty("size").GetInt32());
            Assert.Equal("base64", content.GetProperty("encoding").GetString());
            Assert.Equal(decoded, Convert.FromBase64String(content.GetProperty("text").GetString()));
        }

        [Fact]
        public async Task NativeGzipResponseWritesMeasuredCompression()
        {
            using var directory = new CliTestDirectory();
            byte[] decoded = Enumerable.Repeat((byte)'a', 4 * 1024).ToArray();
            byte[] encoded = SyntheticHar.Compress("gzip", decoded);
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                encoded,
                requestContentType: null,
                responseHeaders:
                    "Content-Type: application/octet-stream\r\nContent-Encoding: gzip\r\n");
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "measured-compression.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "measured-compression.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "measured-compression.har")));
            JsonElement content = Assert.Single(
                    output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("response")
                .GetProperty("content");
            Assert.Equal(decoded.Length - encoded.Length, content.GetProperty("compression").GetInt32());
        }

        [Fact]
        public async Task RepeatedContentEncodingLinesAreCombinedInOrder()
        {
            using var directory = new CliTestDirectory();
            byte[] expected = "repeated content coding"u8.ToArray();
            byte[] gzip = SyntheticHar.Compress("gzip", expected);
            byte[] encoded = SyntheticHar.Compress("br", gzip);
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                encoded,
                requestContentType: null,
                responseHeaders:
                    "Content-Encoding: gzip\r\nContent-Encoding: br\r\n" +
                    "Content-Type: application/octet-stream\r\n");
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "repeated-content-encoding.xmatcap",
                [session]);

            byte[] exported = await ExportResponseBodyAsync(
                directory,
                input,
                "repeated-content-encoding.har");

            Assert.Equal(expected, exported);
        }

        [Fact]
        public async Task MoreThanThreeContentCodingsRefusesTheWholeExport()
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                "body"u8.ToArray(),
                requestContentType: null,
                responseHeaders:
                    "Content-Encoding: gzip\r\nContent-Encoding: br\r\n" +
                    "Content-Encoding: deflate\r\nContent-Encoding: gzip\r\n");
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "too-many-content-codings.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "too-many-content-codings.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            Assert.NotEqual(CliExitCodes.Success, run.ExitCode);
            Assert.Contains(CaptureExportErrorCodes.HarContentUnavailable, run.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "too-many-content-codings.har")));
        }

        [Fact]
        public async Task FramedSazResponseExportsDechunkedContent()
        {
            using var directory = new CliTestDirectory();
            byte[] expected = "hello"u8.ToArray();
            string input = WriteFramedSaz(directory, "framed.saz", expected, contentEncoding: null);

            byte[] exported = await ExportResponseBodyAsync(directory, input, "framed.har");

            Assert.Equal(expected, exported);
        }

        [Fact]
        public async Task FramedAndGzipEncodedSazResponseExportsDecodedContent()
        {
            using var directory = new CliTestDirectory();
            byte[] expected = "hello gzip"u8.ToArray();
            byte[] compressed = SyntheticHar.Compress("gzip", expected);
            string input = WriteFramedSaz(directory, "framed-gzip.saz", compressed, "gzip");

            byte[] exported = await ExportResponseBodyAsync(directory, input, "framed-gzip.har");

            Assert.Equal(expected, exported);
        }

        [Fact]
        public async Task NativeTransferDecodedBodyThatLooksChunkedIsNotDecodedAgain()
        {
            using var directory = new CliTestDirectory();
            byte[] body = "5\r\nhello\r\n0\r\n\r\n"u8.ToArray();
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                body,
                requestContentType: null,
                responseHeaders: "Transfer-Encoding: chunked\r\nContent-Type: application/octet-stream\r\n");
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "native-chunk-like.xmatcap",
                [session]);

            byte[] exported = await ExportResponseBodyAsync(directory, input, "native-chunk-like.har");

            Assert.Equal(body, exported);
        }

        [Fact]
        public async Task BodiesMarkedNotKeptExportAsUnavailable()
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                Array.Empty<byte>(),
                requestContentType: null,
                responseHeaders:
                    $"{RequestReplayDraft.ResponseBodyNotKeptHeader}: unknown\r\nContent-Type: text/plain\r\n");
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            session = new ProxyConnectionModel(
                1,
                "200",
                session.RequestTime,
                session.Duration,
                "https",
                "example.test:443",
                "POST",
                "/entry/1",
                $"POST /entry/1 HTTP/1.1\r\nHost: example.test\r\n" +
                    $"{RequestReplayDraft.RequestBodyNotKeptHeader}: unknown\r\n\r\n",
                Array.Empty<byte>(),
                session.ResponseLineAndHeaders,
                Array.Empty<byte>(),
                "127.0.0.1")
            {
                RecordRowId = 1,
            };
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "not-kept.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "not-kept.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "not-kept.har")));
            JsonElement entry = Assert.Single(
                output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.False(entry.GetProperty("request").TryGetProperty("postData", out _));
            Assert.False(entry.GetProperty("response").GetProperty("content").TryGetProperty("text", out _));
            JsonElement availability = entry.GetProperty("_xmat").GetProperty("availability");
            Assert.Equal("not-kept", availability.GetProperty("requestBody").GetProperty("reason").GetString());
            Assert.Equal("not-kept", availability.GetProperty("responseBody").GetProperty("reason").GetString());
        }

        [Fact]
        public async Task UnavailableResponseExportsStatusZeroWithUnknownHttpVersion()
        {
            using var directory = new CliTestDirectory();
            var session = new ProxyConnectionModel(
                1,
                string.Empty,
                new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc),
                TimeSpan.Zero,
                "https",
                "example.test:443",
                "GET",
                "/entry/1",
                "GET /entry/1 HTTP/1.1\r\nHost: example.test\r\n\r\n",
                Array.Empty<byte>(),
                string.Empty,
                Array.Empty<byte>(),
                "127.0.0.1")
            {
                RecordRowId = 1,
            };
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "unavailable-response.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "unavailable-response.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "unavailable-response.har")));
            JsonElement response = Assert.Single(
                    output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("response");
            Assert.Equal(0, response.GetProperty("status").GetInt32());
            Assert.Equal(string.Empty, response.GetProperty("httpVersion").GetString());
        }

        [Fact]
        public async Task UnknownVersionResponseKeepsItsMultiWordReasonPhrase()
        {
            using var directory = new CliTestDirectory();
            var session = new ProxyConnectionModel(
                1,
                "404",
                new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc),
                TimeSpan.FromMilliseconds(25),
                "https",
                "example.test:443",
                "GET",
                "/missing",
                "GET /missing HTTP/1.1\r\nHost: example.test\r\n\r\n",
                Array.Empty<byte>(),
                "404 Not Found\r\nContent-Type: text/plain\r\n\r\n",
                "missing"u8.ToArray(),
                "127.0.0.1")
            {
                RecordRowId = 1,
            };
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "unknown-response-version.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "unknown-response-version.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, "unknown-response-version.har")));
            JsonElement response = Assert.Single(
                    output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("response");
            Assert.Equal(404, response.GetProperty("status").GetInt32());
            Assert.Equal("Not Found", response.GetProperty("statusText").GetString());
            Assert.Equal(string.Empty, response.GetProperty("httpVersion").GetString());
        }

        [Fact]
        public async Task StoredHarSidecarOverTheTokenLimitIsRefusedBeforeMaterialization()
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                "ok"u8.ToArray(),
                requestContentType: null);
            JsonObject metadata = new()
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = SyntheticHar.Entry(),
                ["availability"] = new JsonObject
                {
                    ["timing"] = "har-total",
                    ["harTimings"] = "reported",
                    ["responseHead"] = "xmat-stored",
                },
            };
            metadata["claims"].AsObject()["_tokenBomb"] = "TOKEN_SLOT";
            string valid = metadata.ToJsonString();
            string hostile = valid.Replace(
                "\"TOKEN_SLOT\"",
                EmptyStringArray(HarCaptureReader.MaximumTokensPerEntry + 1),
                StringComparison.Ordinal);
            Assert.NotEqual(valid, hostile);
            session.SetHarMetadata(hostile);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "hostile-sidecar.xmatcap",
                [session]);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "hostile-sidecar.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");

            Assert.NotEqual(CliExitCodes.Success, run.ExitCode);
            Assert.Contains(CaptureExportErrorCodes.InputLimit, run.ErrorCodes());
            Assert.False(File.Exists(Path.Join(directory.Root, "hostile-sidecar.har")));
        }

        [Fact]
        public async Task CorruptHarSidecarIsOpaqueForXmatcapAndRefusedForInterpretedFormats()
        {
            using var directory = new CliTestDirectory();
            const string CorruptMetadata = "{\"schema\":\"xmat-har/1\",\"claims\":";
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                "ok"u8.ToArray(),
                requestContentType: null);
            session.SetHarMetadata(CorruptMetadata);
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "corrupt-sidecar.xmatcap",
                [session]);

            XmatRun copied = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "corrupt-sidecar-copy.xmatcap",
                "--format",
                "xmatcap");
            XmatRun har = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "corrupt-sidecar.har",
                "--format",
                "har",
                "--allow-lossy-har-timings");
            XmatRun saz = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                "corrupt-sidecar.saz",
                "--format",
                "saz");

            CliAssert.ExitCode(CliExitCodes.Success, copied);
            using (var database = new SqLtReadonlyDatabase(
                Path.Join(directory.Root, "corrupt-sidecar-copy.xmatcap")))
            {
                IDataRecord row = Assert.Single(
                    database.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                Assert.Equal(CorruptMetadata, WebProxyCaptureSchema.ReadHarMetadata(row));
            }
            foreach (XmatRun refused in new[] { har, saz })
            {
                Assert.NotEqual(CliExitCodes.Success, refused.ExitCode);
                Assert.Contains(CaptureExportErrorCodes.InvalidBody, refused.ErrorCodes());
            }
            Assert.False(File.Exists(Path.Join(directory.Root, "corrupt-sidecar.har")));
            Assert.False(File.Exists(Path.Join(directory.Root, "corrupt-sidecar.saz")));
        }

        [Fact]
        public async Task UnrecognizedBodyAvailabilityReasonIsRefusedWithoutEchoingIt()
        {
            using var directory = new CliTestDirectory();
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                "ok"u8.ToArray(),
                requestContentType: null);
            JsonObject claims = SyntheticHar.Entry();
            claims["timings"] = new JsonObject();
            claims["request"].AsObject()["bodySize"] = -1;
            JsonObject metadata = new()
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = claims,
                ["availability"] = new JsonObject
                {
                    ["requestHead"] = "synthesized-har-decoded",
                    ["responseHead"] = "synthesized-har-decoded",
                    ["requestVersion"] = "reported",
                    ["responseVersion"] = "reported",
                    ["responseMimeType"] = "reported",
                    ["requestBody"] = new JsonObject
                    {
                        ["state"] = "unavailable",
                        ["shape"] = "no-post-data",
                        ["reason"] = SyntheticHar.Secret,
                    },
                    ["responseBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = "content-text",
                        ["byteLength"] = 2,
                        ["representation"] = "utf8-transcoded",
                        ["storage"] = "session-body",
                    },
                    ["timing"] = "unavailable",
                    ["harTimings"] = "missing",
                    ["wireFraming"] = "unavailable",
                    ["transferSizes"] = "har-claimed",
                },
            };
            session.SetHarMetadata(metadata.ToJsonString());
            string input = CaptureExportViewTests.WriteCapture(
                directory.Root,
                "unknown-body-reason.xmatcap",
                [session]);

            foreach ((string format, string output) in new[]
            {
                ("har", "unknown-body-reason.har"),
                ("saz", "unknown-body-reason.saz"),
            })
            {
                var args = new List<string>
                {
                    "export",
                    Path.GetFileName(input),
                    "--out",
                    output,
                    "--format",
                    format,
                };
                if (format == "har")
                {
                    args.Add("--allow-lossy-har-timings");
                }
                XmatRun run = await XmatProcess.RunAsync(directory.Root, args.ToArray());

                Assert.NotEqual(CliExitCodes.Success, run.ExitCode);
                Assert.Contains(CaptureExportErrorCodes.InvalidBody, run.ErrorCodes());
                Assert.DoesNotContain(SyntheticHar.Secret, run.Stdout + run.Stderr, StringComparison.Ordinal);
                Assert.False(File.Exists(Path.Join(directory.Root, output)));
            }
        }

        [Fact]
        public async Task RequestTextUsesStandardPostDataAndBinaryUsesThePrivateByteForm()
        {
            using var directory = new CliTestDirectory();
            byte[] text = Encoding.UTF8.GetBytes("hello caf\u00e9");
            byte[] binary = { 0, 0xFF, 1, 0x80 };
            string input = Path.Join(directory.Root, "requests.saz");
            SazArchive.Write(input, new[]
            {
                Session(1, text, "ok"u8.ToArray(), "text/plain; charset=utf-8"),
                Session(2, binary, "ok"u8.ToArray(), "application/octet-stream"),
            });
            string outputPath = Path.Join(directory.Root, "requests.har");

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                Path.GetFileName(outputPath),
                "--format",
                "har",
                "--allow-lossy-har-timings");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            JsonElement report = run.Json();
            Assert.Contains(
                report.GetProperty("warnings").EnumerateArray(),
                warning => warning.GetProperty("code").GetString() == "export.har.request-body-private");
            using JsonDocument output = JsonDocument.Parse(File.ReadAllBytes(outputPath));
            JsonElement[] entries = output.RootElement.GetProperty("log").GetProperty("entries")
                .EnumerateArray().ToArray();
            Assert.Equal("hello caf\u00e9", entries[0].GetProperty("request").GetProperty("postData")
                .GetProperty("text").GetString());
            Assert.False(entries[0].GetProperty("_xmat").TryGetProperty("requestBody", out _));
            Assert.False(entries[1].GetProperty("request").TryGetProperty("postData", out _));
            JsonElement privateBody = entries[1].GetProperty("_xmat").GetProperty("requestBody");
            Assert.Equal("base64", privateBody.GetProperty("encoding").GetString());
            Assert.Equal(binary.Length, privateBody.GetProperty("byteLength").GetInt32());
            Assert.Equal(binary, Convert.FromBase64String(privateBody.GetProperty("data").GetString()));
        }

        [Fact]
        public async Task SanitizedHarDropsSensitiveSidecarCookiesParametersCommentsAndExtensions()
        {
            using var directory = new CliTestDirectory();
            JsonObject entry = SyntheticHar.Entry();
            entry["comment"] = SyntheticHar.Secret;
            entry["serverIPAddress"] = "203.0.113.7";
            entry["connection"] = SyntheticHar.Secret;
            entry["_entrySecret"] = SyntheticHar.Secret;
            entry["timings"].AsObject()["comment"] = SyntheticHar.Secret;
            entry["timings"].AsObject()["_x"] = SyntheticHar.Secret;
            entry["cache"] = new JsonObject
            {
                ["comment"] = SyntheticHar.Secret,
                ["_cacheSecret"] = SyntheticHar.Secret,
            };
            JsonObject request = entry["request"].AsObject();
            request["comment"] = SyntheticHar.Secret;
            request["url"] =
                $"https://user:{SyntheticHar.Secret}@example.test/path?access_token={SyntheticHar.Secret}";
            request["queryString"] = SyntheticHar.NameValues(("access_token", SyntheticHar.Secret));
            request["cookies"] = new JsonArray(new JsonObject
            {
                ["name"] = "session",
                ["value"] = SyntheticHar.Secret,
                ["comment"] = SyntheticHar.Secret,
                ["_cookieSecret"] = SyntheticHar.Secret,
            });
            request["headers"] = SyntheticHar.Headers(
                ("Host", "example.test"),
                ("Authorization", "Bearer " + SyntheticHar.Secret),
                ("Content-Type", "application/json"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "application/json",
                ["text"] = $"{{\"access_token\":\"{SyntheticHar.Secret}\"}}",
                ["comment"] = SyntheticHar.Secret,
                ["_postSecret"] = SyntheticHar.Secret,
            };
            JsonObject response = entry["response"].AsObject();
            response["comment"] = SyntheticHar.Secret;
            response["redirectURL"] = $"https://example.test/?token={SyntheticHar.Secret}";
            response["cookies"] = new JsonArray(new JsonObject
            {
                ["name"] = "session",
                ["value"] = SyntheticHar.Secret,
            });
            response["headers"] = SyntheticHar.Headers(
                ("Content-Type", "application/json"),
                ("Set-Cookie", "session=" + SyntheticHar.Secret));
            response["content"] = new JsonObject
            {
                ["size"] = SyntheticHar.Secret.Length,
                ["mimeType"] = "application/json",
                ["text"] = $"{{\"access_token\":\"{SyntheticHar.Secret}\"}}",
                ["_contentSecret"] = SyntheticHar.Secret,
            };
            string input = SyntheticHar.Write(directory.Root, "private.har", SyntheticHar.Document(entry));
            string outputPath = Path.Join(directory.Root, "sanitized.har");

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                Path.GetFileName(outputPath),
                "--format",
                "sanitized-har");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            JsonElement report = run.Json();
            string error = run.Stderr;
            string output = File.ReadAllText(outputPath);
            Assert.DoesNotContain(SyntheticHar.Secret, output + report.GetRawText() + error, StringComparison.Ordinal);
            Assert.DoesNotContain("_entrySecret", output, StringComparison.Ordinal);
            Assert.DoesNotContain("_cookieSecret", output, StringComparison.Ordinal);
            Assert.DoesNotContain("_postSecret", output, StringComparison.Ordinal);
            Assert.DoesNotContain("_contentSecret", output, StringComparison.Ordinal);
            Assert.DoesNotContain("_cacheSecret", output, StringComparison.Ordinal);
            Assert.DoesNotContain("\"comment\"", WrittenTimings(output), StringComparison.Ordinal);
            Assert.DoesNotContain("\"_x\"", WrittenTimings(output), StringComparison.Ordinal);
            using JsonDocument document = JsonDocument.Parse(output);
            AssertNoSecret(document.RootElement);
            AssertNoSecret(report);
            JsonElement written = Assert.Single(
                document.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray());
            Assert.True(written.TryGetProperty("_xmat", out _));

            static string WrittenTimings(string json)
            {
                using JsonDocument parsed = JsonDocument.Parse(json);
                return Assert.Single(parsed.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                    .GetProperty("timings")
                    .GetRawText();
            }
        }

        private static ProxyConnectionModel Session(
            int number,
            byte[] request,
            byte[] response,
            string requestContentType,
            string responseHeaders = "Content-Type: text/plain; charset=utf-8\r\n")
        {
            string requestHeaders = requestContentType == null
                ? "Host: example.test\r\n"
                : $"Host: example.test\r\nContent-Type: {requestContentType}\r\nContent-Length: {request.Length}\r\n";
            return new ProxyConnectionModel(
                number,
                "200",
                new DateTime(2026, 12, 18, 12, 0, number, DateTimeKind.Utc),
                TimeSpan.FromMilliseconds(25),
                "https",
                "example.test:443",
                request.Length == 0 ? "GET" : "POST",
                $"/entry/{number}",
                $"{(request.Length == 0 ? "GET" : "POST")} /entry/{number} HTTP/1.1\r\n{requestHeaders}\r\n",
                request,
                $"HTTP/1.1 200 OK\r\n{responseHeaders}\r\n",
                response,
                "127.0.0.1")
            {
                RecordRowId = number,
            };
        }

        private static ProxyConnectionModel ReadHar(string path)
        {
            using FileStream input = File.OpenRead(path);
            return Assert.Single(
                HarCaptureReader.Read(input, AnalysisLimits.Default, CancellationToken.None).Records);
        }

        private static string HeaderHistory(JsonElement entry) =>
            entry.GetProperty("_xmat").GetProperty("headerHistory").GetString();

        private static void AssertUniqueXmatIdentityFields(JsonElement entry)
        {
            JsonElement xmat = entry.GetProperty("_xmat");
            Assert.Single(xmat.EnumerateObject(), property => property.Name == "schema");
            Assert.Single(xmat.EnumerateObject(), property => property.Name == "headerHistory");
        }

        private static ProxyConnectionModel SessionWithResponseRepresentation(
            string representation,
            string encoding,
            string shape = "content-text")
        {
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                "ok"u8.ToArray(),
                requestContentType: null);
            JsonObject claims = SyntheticHar.Entry();
            JsonObject content = claims["response"].AsObject()["content"].AsObject();
            content.Remove("text");
            if (encoding == null)
            {
                content.Remove("encoding");
            }
            else
            {
                content["encoding"] = encoding;
            }
            JsonObject metadata = new()
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = claims,
                ["availability"] = new JsonObject
                {
                    ["requestHead"] = "synthesized-har-decoded",
                    ["responseHead"] = "synthesized-har-decoded",
                    ["requestVersion"] = "reported",
                    ["responseVersion"] = "reported",
                    ["responseMimeType"] = "reported",
                    ["requestBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = "no-post-data",
                        ["byteLength"] = 0,
                        ["representation"] = "utf8-transcoded",
                        ["storage"] = "session-body",
                    },
                    ["responseBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = shape,
                        ["byteLength"] = 2,
                        ["representation"] = representation,
                        ["storage"] = "session-body",
                    },
                    ["timing"] = "har-total",
                    ["harTimings"] = "reported",
                    ["wireFraming"] = "unavailable",
                    ["transferSizes"] = "har-claimed",
                },
            };
            session.SetHarMetadata(metadata.ToJsonString());
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            return session;
        }

        private static ProxyConnectionModel SessionWithContentSizeMetadata(
            object size,
            object label,
            long? interpretedSize)
        {
            ProxyConnectionModel session = Session(
                1,
                Array.Empty<byte>(),
                "ok"u8.ToArray(),
                requestContentType: null);
            JsonObject claims = SyntheticHar.Entry();
            JsonObject content = claims["response"].AsObject()["content"].AsObject();
            content.Remove("text");
            switch (size)
            {
                case null:
                    content.Remove("size");
                    break;
                case string text:
                    content["size"] = text;
                    break;
                case int integer:
                    content["size"] = integer;
                    break;
                default:
                    throw new InvalidOperationException();
            }
            var availability = new JsonObject
            {
                ["requestHead"] = "synthesized-har-decoded",
                ["responseHead"] = "synthesized-har-decoded",
                ["requestVersion"] = "reported",
                ["responseVersion"] = "reported",
                ["responseMimeType"] = "reported",
                ["requestBody"] = new JsonObject
                {
                    ["state"] = "available",
                    ["shape"] = "no-post-data",
                    ["byteLength"] = 0,
                    ["representation"] = "utf8-transcoded",
                    ["storage"] = "session-body",
                },
                ["responseBody"] = new JsonObject
                {
                    ["state"] = "available",
                    ["shape"] = "content-text",
                    ["byteLength"] = 2,
                    ["representation"] = "utf8-transcoded",
                    ["storage"] = "session-body",
                },
                ["timing"] = "har-total",
                ["harTimings"] = "reported",
                ["wireFraming"] = "unavailable",
                ["transferSizes"] = "har-claimed",
            };
            if (label != null)
            {
                switch (label)
                {
                    case string text:
                        availability["responseBodySize"] = text;
                        break;
                    case int integer:
                        availability["responseBodySize"] = integer;
                        break;
                    default:
                        throw new InvalidOperationException();
                }
            }
            if (interpretedSize.HasValue)
            {
                availability["responseBodySizeValue"] = interpretedSize.Value;
            }
            session.SetHarMetadata(new JsonObject
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = claims,
                ["availability"] = availability,
            }.ToJsonString());
            session.SetHeaderProvenance(HeaderProvenance.NoKnownLoss);
            return session;
        }

        private static string EmptyStringArray(int count)
        {
            var result = new StringBuilder(checked((count * 3) + 2));
            result.Append('[');
            for (var index = 0; index < count; index++)
            {
                if (index != 0)
                {
                    result.Append(',');
                }
                result.Append("\"\"");
            }
            return result.Append(']').ToString();
        }

        private static async Task<byte[]> ExportResponseBodyAsync(
            CliTestDirectory directory,
            string input,
            string outputName)
        {
            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                "export",
                Path.GetFileName(input),
                "--out",
                outputName,
                "--format",
                "har",
                "--allow-lossy-har-timings");
            CliAssert.ExitCode(CliExitCodes.Success, run);
            using JsonDocument output = JsonDocument.Parse(
                File.ReadAllBytes(Path.Join(directory.Root, outputName)));
            JsonElement content = Assert.Single(
                    output.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray())
                .GetProperty("response")
                .GetProperty("content");
            return Convert.FromBase64String(content.GetProperty("text").GetString());
        }

        private static string WriteFramedSaz(
            CliTestDirectory directory,
            string name,
            byte[] payload,
            string contentEncoding)
        {
            string path = Path.Join(directory.Root, name);
            string coding = contentEncoding == null
                ? string.Empty
                : $"Content-Encoding: {contentEncoding}\r\n";
            byte[] framing = Encoding.ASCII.GetBytes($"{payload.Length:X}\r\n")
                .Concat(payload)
                .Concat("\r\n0\r\n\r\n"u8.ToArray())
                .ToArray();
            SazArchive.WriteRaw(
                path,
                "GET https://example.test/ HTTP/1.1\r\nHost: example.test\r\n\r\n"u8.ToArray(),
                Encoding.Latin1.GetBytes(
                    "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n" +
                    coding +
                    "Content-Type: application/octet-stream\r\n\r\n")
                    .Concat(framing)
                    .ToArray());
            return path;
        }

        private static void AssertNoSecret(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        Assert.DoesNotContain(SyntheticHar.Secret, property.Name, StringComparison.Ordinal);
                        AssertNoSecret(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        AssertNoSecret(item);
                    }
                    break;
                case JsonValueKind.String:
                    string value = element.GetString();
                    Assert.DoesNotContain(SyntheticHar.Secret, value, StringComparison.Ordinal);
                    try
                    {
                        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(value));
                        Assert.DoesNotContain(SyntheticHar.Secret, decoded, StringComparison.Ordinal);
                    }
                    catch (FormatException)
                    {
                    }
                    break;
            }
        }
    }
}
