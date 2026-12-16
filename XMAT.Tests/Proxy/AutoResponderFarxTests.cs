// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Text;
using System.Xml;
using XMAT.Operations.AutoResponder;
using XMAT.Tests.Fixtures;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public class AutoResponderFarxTests
    {
        private const int MaximumFileBytes = 4 * 1024 * 1024;
        private const int MaximumBodyBytes = 1024 * 1024;
        private const int MaximumHeaderBytes = 64 * 1024;

        [Theory]
        [InlineData("fiddler-export.farx", 20)]
        [InlineData("input-legacy.farx", 3)]
        [InlineData("input-encoded.farx", 1)]
        [InlineData("roundtrip-legacy.farx", 3)]
        [InlineData("roundtrip-encoded.farx", 1)]
        [InlineData("input-not-space.farx", 4)]
        [InlineData("fiddler-not-space-import.farx", 4)]
        [InlineData("fiddler-not-space-added.farx", 2)]
        public void EveryFiddlerGolden_ParsesAtomically(string name, int entries)
        {
            AutoResponderFarxImportResult imported = ReadFixture(name);

            Assert.Equal(entries, imported.Entries.Count);
            Assert.Equal(entries, imported.Converted + imported.Approximated + imported.Unsupported);
        }

        [Fact]
        public void FiddlerGolden_ImportsSupportedApproximatedAndOpaqueEntriesInOrder()
        {
            AutoResponderFarxImportResult imported = ReadFixture("fiddler-export.farx");

            Assert.Equal(20, imported.Entries.Count);
            Assert.Equal(6, imported.Converted);
            Assert.Equal(2, imported.Approximated);
            Assert.Equal(12, imported.Unsupported);
            Assert.Equal(8, imported.Rules.Rules.Count);
            Assert.True(imported.Indeterminate);
            Assert.True(imported.Rules.LocalNotFound);
            Assert.Equal(Enumerable.Range(0, 20), imported.Entries.Select(entry => entry.OriginalIndex));

            AutoResponderRule json = Assert.Single(imported.Rules.Rules, rule =>
                rule.Pattern == "http://example.test/embedded-json");
            Assert.Equal(AutoResponderMatchComparison.Ordinal, json.MatchComparison);
            Assert.Equal(2, json.HeadersText.Split("X-Multi:", StringSplitOptions.None).Length - 1);
            Assert.Equal("{\"ok\":true,\"text\":\"café\"}",
                Encoding.UTF8.GetString(Convert.FromBase64String(json.BodyText)));

            AutoResponderRule binary = Assert.Single(imported.Rules.Rules, rule =>
                rule.Pattern == "example.test/embedded-binary");
            Assert.Equal(0, binary.DelayMilliseconds);
            Assert.Equal(256, Convert.FromBase64String(binary.BodyText).Length);
            Assert.Equal("farx.converted.latency-not-applied", imported.Entries[17].ReasonCode);

            Assert.Contains(imported.Entries, entry =>
                entry.OriginalIndex == 19 &&
                entry.ReasonCode == "farx.unsupported.content-encoding");
        }

        [Fact]
        public void LegacyGolden_UsesFiddlerCaseAndLatencySemantics()
        {
            AutoResponderFarxImportResult imported = ReadFixture("input-legacy.farx");

            Assert.Equal(3, imported.Entries.Count);
            Assert.Equal(1, imported.Converted);
            Assert.Equal(1, imported.Approximated);
            Assert.Equal(1, imported.Unsupported);
            AutoResponderRule status = imported.Rules.Rules[0];
            Assert.Equal(AutoResponderMatchMode.Contains, status.MatchMode);
            Assert.Equal(AutoResponderMatchComparison.OrdinalIgnoreCase, status.MatchComparison);
            Assert.False(status.Enabled);
            Assert.True(status.WithEnabled(true).Matches(
                "GET", new Uri("http://EXAMPLE.TEST/LEGACY-PLAIN")));
            AutoResponderRule drop = imported.Rules.Rules[1];
            Assert.Equal("PUT", drop.Method);
            Assert.True(drop.Matches("put", new Uri("http://example.test/LEGACY-PUT")));
        }

        [Fact]
        public void PlainAndNotMatches_AreOrdinalIgnoreCase()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"Example.Test/Case\" Action=\"*drop\" Enabled=\"true\" />" +
                "<ResponseRule Match=\"NOT:Example.Test/Blocked\" Action=\"*reset\" Enabled=\"true\" />"));

            AutoResponderRule contains = imported.Rules.Rules[0];
            AutoResponderRule not = imported.Rules.Rules[1];
            Assert.True(contains.Matches("GET", new Uri("http://example.test/case")));
            Assert.False(not.Matches("GET", new Uri("http://example.test/BLOCKED")));
            Assert.True(not.Matches("GET", new Uri("http://example.test/other")));
        }

        [Fact]
        public void NotLeadingOperandWhitespace_RoundTripsAndSurvivesARebuild()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"NOT: x\" Action=\"*drop\" Enabled=\"true\" />"));
            AutoResponderRule original = Assert.Single(imported.Rules.Rules);
            Assert.Equal(" x", original.Pattern);
            Assert.True(original.Matches("GET", new Uri("http://example.test/x")));

            var rules = new AutoResponderRules();
            rules.ApplyImport(imported.Rules);
            XmlElement unchanged = FirstRule(AutoResponderFarxWriter.Plan(rules.Published(out _)).Content);
            Assert.Equal("NOT: x", unchanged.GetAttribute("Match"));

            var rebuilt = new AutoResponderRule(
                original.Pattern, original.Method, 0, "", "", 0,
                matchMode: original.MatchMode, enabled: original.Enabled, id: original.Id,
                action: AutoResponderAction.Reset, matchComparison: original.MatchComparison);
            rules.Replace(rules.Items[0], rebuilt);
            AutoResponderFarxExportResult exported = AutoResponderFarxWriter.Plan(rules.Published(out _));
            Assert.True(exported.CanPublish);
            Assert.Equal("NOT: x", FirstRule(exported.Content).GetAttribute("Match"));
            using var stream = new MemoryStream(exported.Content);
            AutoResponderRule restored = Assert.Single(
                AutoResponderFarxFileReader.Read(stream, CancellationToken.None).Rules.Rules);
            Assert.Equal(" x", restored.Pattern);
            Assert.True(restored.Matches("GET", new Uri("http://example.test/x")));
            Assert.Equal(AutoResponderAction.Reset, restored.Action);
        }

        [Fact]
        public void FiddlerNotWhitespace_RoundTripsLeadingOperandsAndSurvivesRebuild()
        {
            AutoResponderFarxImportResult imported = ReadFixture("fiddler-not-space-import.farx");
            string[] expected =
            [
                " example.test/leading",
                "example.test/trailing",
                "  example.test/two-leading",
                "example.test/none",
            ];
            Assert.Equal(expected, imported.Rules.Rules.Select(rule => rule.Pattern));
            Assert.True(imported.Rules.Rules[0].WithEnabled(true).Matches(
                "GET", new Uri("http://example.test/leading")));

            AutoResponderFarxExportResult unchanged = AutoResponderFarxWriter.Plan(imported.Rules);
            Assert.Equal(expected.Select(pattern => "NOT:" + pattern), FarxMatches(unchanged.Content));

            var rules = new AutoResponderRules();
            rules.ApplyImport(imported.Rules);
            AutoResponderRule first = rules.Items[0];
            var edited = new AutoResponderRule(
                first.Pattern, first.Method, 405, "", "", 0,
                matchMode: first.MatchMode, enabled: first.Enabled, id: first.Id,
                matchComparison: first.MatchComparison);
            rules.Replace(first, edited);
            AutoResponderFarxExportResult rebuilt = AutoResponderFarxWriter.Plan(rules.Published(out _));
            Assert.Equal("NOT: example.test/leading", FarxMatches(rebuilt.Content)[0]);
            using var stream = new MemoryStream(rebuilt.Content);
            Assert.Equal(" example.test/leading", AutoResponderFarxFileReader.Read(
                stream, CancellationToken.None).Rules.Rules[0].Pattern);
        }

        [Fact]
        public void InputNotWhitespace_NormalizesLikeFiddlerAndPreservesTheOriginalAttribute()
        {
            AutoResponderFarxImportResult input = ReadFixture("input-not-space.farx");
            AutoResponderFarxImportResult classic = ReadFixture("fiddler-not-space-import.farx");

            Assert.Equal(
                classic.Rules.Rules.Select(rule => rule.Pattern),
                input.Rules.Rules.Select(rule => rule.Pattern));
            Assert.Equal(" example.test/leading", input.Rules.Rules[0].Pattern);
            Assert.Equal("  example.test/two-leading", input.Rules.Rules[2].Pattern);
            Assert.Equal("example.test/trailing", input.Rules.Rules[1].Pattern);
            Assert.Equal("NOT:example.test/trailing ",
                input.Rules.Farx.Entries[1].Match);
            Assert.Equal("farx.note.match-trimmed", input.Entries[1].NoteCode);
            Assert.Equal(AutoResponderFarxDisposition.Approximated, input.Entries[1].Disposition);
            Assert.Equal("farx.approximated.status", input.Entries[1].ReasonCode);
            Assert.Equal(1, AutoResponderFarxOperation.Summary(
                input.Entries, input.Indeterminate, published: false)
                .Reasons["farx.note.match-trimmed"]);

            string[] targets =
            [
                "http://example.test/leading",
                "http://example.test/trailing",
                "http://example.test/two-leading",
                "http://example.test/none",
            ];
            bool[] verdicts = [true, false, true, false];
            for (int index = 0; index < targets.Length; index++)
            {
                bool classicMatch = classic.Rules.Rules[index].WithEnabled(true).Matches(
                    "GET", new Uri(targets[index]));
                bool inputMatch = input.Rules.Rules[index].WithEnabled(true).Matches(
                    "GET", new Uri(targets[index]));
                if (verdicts[index])
                {
                    Assert.True(classicMatch);
                    Assert.True(inputMatch);
                }
                else
                {
                    Assert.False(classicMatch);
                    Assert.False(inputMatch);
                }
            }

            AutoResponderRuleSet native = new AutoResponderRules().StageImport(
                AutoResponderRules.Serialize(input.Rules));
            Assert.Equal("farx.note.match-trimmed", native.Farx.Entries[1].NoteCode);
            AutoResponderFarxExportResult roundTrip = AutoResponderFarxWriter.Plan(native);
            Assert.True(roundTrip.CanPublish);
            using (var stream = new MemoryStream(roundTrip.Content))
            {
                AutoResponderFarxImportResult restored =
                    AutoResponderFarxFileReader.Read(stream, CancellationToken.None);
                Assert.Equal(
                    input.Rules.Rules.Select(rule => rule.Pattern),
                    restored.Rules.Rules.Select(rule => rule.Pattern));
            }

            var rules = new AutoResponderRules();
            rules.ApplyImport(input.Rules);
            AutoResponderRule trailing = rules.Items[1];
            var edited = new AutoResponderRule(
                trailing.Pattern, trailing.Method, 405, "", "", 0,
                matchMode: trailing.MatchMode, enabled: trailing.Enabled, id: trailing.Id,
                matchComparison: trailing.MatchComparison);
            rules.Replace(trailing, edited);
            AutoResponderFarxExportResult rebuilt = AutoResponderFarxWriter.Plan(rules.Published(out _));
            Assert.True(rebuilt.CanPublish);
            Assert.Equal("NOT:example.test/trailing", FarxMatches(rebuilt.Content)[1]);
        }

        [Fact]
        public void FiddlerAddedNotWhitespace_KeepsLeadingAndTrimsTrailing()
        {
            AutoResponderFarxImportResult imported = ReadFixture("fiddler-not-space-added.farx");

            Assert.Equal(
                new[] { " example.test/added-leading", "example.test/added-trailing" },
                imported.Rules.Rules.Select(rule => rule.Pattern));
        }

        [Fact]
        public void ParsingTrimsCopiesButPreservesOriginalAttributes()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"  METHOD:GET   Example.Test/Path  \" " +
                "Action=\"  *drop  \" Enabled=\" true \" Latency=\" 5 \" />"));

            AutoResponderRule rule = Assert.Single(imported.Rules.Rules);
            Assert.Equal(("GET", "Example.Test/Path", AutoResponderAction.Drop, 5),
                (rule.Method, rule.Pattern, rule.Action, rule.DelayMilliseconds));
            AutoResponderFarxSourceEntry source = Assert.Single(imported.Rules.Farx.Entries);
            Assert.Equal("  METHOD:GET   Example.Test/Path  ", source.Match);
            Assert.Equal("  *drop  ", source.Action);
            Assert.Equal(" true ", source.Enabled);
            Assert.Equal(" 5 ", source.Latency);
            AutoResponderFarxEntryReport report = Assert.Single(imported.Entries);
            Assert.Equal(AutoResponderFarxDisposition.Converted, report.Disposition);
            Assert.Equal("farx.note.match-trimmed", report.NoteCode);
        }

        [Fact]
        public void MatchTrimmingAllowsOuterCrLfButRejectsInternalCrLf()
        {
            AutoResponderFarxImportResult outer = ReadText(Farx(
                "<ResponseRule Match=\"&#13;&#10;NOT: x&#13;&#10;\" " +
                "Action=\"*drop\" Enabled=\"true\" />"));
            AutoResponderRule normalized = Assert.Single(outer.Rules.Rules);
            Assert.Equal(" x", normalized.Pattern);
            Assert.Equal(AutoResponderFarxDisposition.Converted, Assert.Single(outer.Entries).Disposition);
            Assert.Equal("farx.note.match-trimmed", outer.Entries[0].NoteCode);
            Assert.Equal("\r\nNOT: x\r\n", outer.Rules.Farx.Entries[0].Match);

            AutoResponderFarxImportResult internalBreak = ReadText(Farx(
                "<ResponseRule Match=\"NOT: x&#13;&#10;y\" Action=\"*drop\" Enabled=\"true\" />"));
            Assert.Empty(internalBreak.Rules.Rules);
            Assert.Equal("farx.unsupported.match", Assert.Single(internalBreak.Entries).ReasonCode);
            Assert.Null(internalBreak.Entries[0].NoteCode);
            Assert.Equal("NOT: x\r\ny", internalBreak.Rules.Farx.Entries[0].Match);
        }

        [Fact]
        public void EncodedRule_RoundTripsOpaqueAttributesDisabled()
        {
            AutoResponderFarxImportResult imported = ReadFixture("input-encoded.farx");
            AutoResponderFarxExportResult exported = AutoResponderFarxWriter.Plan(imported.Rules);

            Assert.True(exported.CanPublish);
            Assert.Equal(1, exported.Unsupported);
            var document = new XmlDocument();
            document.LoadXml(Encoding.UTF8.GetString(exported.Content));
            XmlElement rule = Assert.IsType<XmlElement>(
                document.SelectSingleNode("/AutoResponder/State/ResponseRule"));
            Assert.Equal(" {\"matches\": [\"^^NA==*Y29udGFpbnM=*aHR0cDovL2V4YW1wbGUudGVzdC9lbmNvZGVk\"],\"matchCondition\":1}",
                rule.GetAttribute("Match"));
            Assert.Equal(" [\"^^Ng==**cmVwbGFjZQ==*Zm9v*YmFy\"]", rule.GetAttribute("Action"));
            Assert.Equal("encoded sample", rule.GetAttribute("Comment"));
            Assert.Equal("false", rule.GetAttribute("Enabled"));
            Assert.Equal("false", document.SelectSingleNode("/AutoResponder/State")?.Attributes?["Enabled"]?.Value);
        }

        [Fact]
        public void SupportedRules_RoundTripThroughFarxWithEquivalentMatchesActionsAndLatency()
        {
            string headers = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                "HTTP/1.1 201 Created\r\nX-Order: one\r\nX-Order: two\r\n\r\n"));
            string body = Convert.ToBase64String(Encoding.UTF8.GetBytes("created"));
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"METHOD:POST example.test/drop\" Action=\"*drop\" Enabled=\"true\" Latency=\"25\" />" +
                $"<ResponseRule Match=\"EXACT:http://example.test/body\" Action=\"body\" Enabled=\"true\" " +
                $"Headers=\"{headers}\" Body=\"{body}\" />"));

            AutoResponderFarxExportResult exported = AutoResponderFarxWriter.Plan(imported.Rules);
            using var stream = new MemoryStream(exported.Content);
            AutoResponderFarxImportResult restored =
                AutoResponderFarxFileReader.Read(stream, CancellationToken.None);

            Assert.True(exported.CanPublish);
            Assert.Equal(2, restored.Converted);
            AutoResponderRule drop = restored.Rules.Rules[0];
            Assert.Equal((AutoResponderAction.Drop, 25, "POST"),
                (drop.Action, drop.DelayMilliseconds, drop.Method));
            Assert.True(drop.Matches("post", new Uri("http://EXAMPLE.TEST/DROP")));
            AutoResponderRule response = restored.Rules.Rules[1];
            Assert.Equal(201, response.Status);
            Assert.Equal(2, response.HeadersText.Split("X-Order:", StringSplitOptions.None).Length - 1);
            Assert.Equal("created", Encoding.UTF8.GetString(Convert.FromBase64String(response.BodyText)));
            ServerResponse head = response.CreateResponse(new ClientRequest
            {
                Method = "HEAD",
                Version = "HTTP/1.1",
            });
            Assert.Empty(head.BodyBytes);
            Assert.Equal("7", head.ContentHeaders["Content-Length"]);
        }

        [Fact]
        public void NativeVersion4_PreservesOpaqueEntriesAndIndeterminatePreview()
        {
            AutoResponderFarxImportResult imported = ReadFixture("fiddler-export.farx");
            string json = AutoResponderRules.Serialize(imported.Rules);

            Assert.Contains("\"version\": 4", json, StringComparison.Ordinal);
            AutoResponderRuleSet restored = new AutoResponderRules().StageImport(json);
            Assert.True(restored.HasEnabledUnresolved);
            Assert.Equal(imported.Rules.Rules.Count, restored.Rules.Count);
            Assert.Equal(imported.Entries.Count, restored.Farx.Entries.Count);

            AutoResponderMatchResult preview = AutoResponderRulesOperation.Test(
                restored, "GET", new Uri("http://example.test/embedded-json"));
            Assert.Equal("indeterminate", preview.Verdict);
            Assert.Null(preview.MatchedRuleIndex);
            Assert.True(AutoResponderFarxWriter.Plan(restored).CanPublish);

            AutoResponderMatchResult reviewed = AutoResponderRulesOperation.Test(
                restored.WithFarxReviewed(), "GET", new Uri("http://example.test/embedded-json"));
            Assert.Equal("matched", reviewed.Verdict);
            Assert.Equal(6, reviewed.MatchedRuleIndex);

            string untrustedReason = json.Replace(
                "farx.unsupported.file-action", "private-reason-canary", StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => new AutoResponderRules().StageImport(untrustedReason));
        }

        [Fact]
        public void SourceEnabledApproximation_RemainsUnresolvedUntilConversionReview()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"example.test/redirect\" Action=\"*redir:http://example.test/next\" " +
                "Enabled=\"true\" />"));

            AutoResponderRule approximation = Assert.Single(imported.Rules.Rules);
            Assert.False(approximation.Enabled);
            Assert.Equal(AutoResponderFarxDisposition.Approximated, Assert.Single(imported.Entries).Disposition);
            Assert.True(imported.Indeterminate);
            Assert.True(imported.Rules.HasEnabledUnresolved);

            AutoResponderFarxExportResult consentedExport = AutoResponderFarxWriter.Plan(imported.Rules);
            Assert.True(consentedExport.CanPublish);
            Assert.True(imported.Rules.HasEnabledUnresolved);

            AutoResponderRuleSet reviewed = imported.Rules.WithFarxReviewed();
            Assert.False(reviewed.HasEnabledUnresolved);
            Assert.Equal("unmatched", AutoResponderRulesOperation.Test(
                reviewed, "GET", new Uri("http://example.test/redirect")).Verdict);

            AutoResponderFarxImportResult disabledSource = ReadText(Farx(
                "<ResponseRule Match=\"example.test/status\" Action=\"*404\" Enabled=\"false\" />"));
            Assert.False(disabledSource.Indeterminate);
        }

        [Fact]
        public void EmbeddedResponse_StripsFramingAndPreservesRepeatedHeaders()
        {
            string headers = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nConnection: keep-alive, X-Hop\r\nX-Hop: remove\r\n" +
                "Transfer-Encoding: identity\r\nContent-Length: 99\r\nX-Multi: a\r\nX-Multi: b\r\n\r\n"));
            string body = Convert.ToBase64String(Encoding.UTF8.GetBytes("body"));
            AutoResponderFarxImportResult imported = ReadText(Farx(
                $"<ResponseRule Match=\"example.test/path\" Action=\"embedded\" Enabled=\"true\" Headers=\"{headers}\" Body=\"{body}\" />"));

            AutoResponderRule rule = Assert.Single(imported.Rules.Rules);
            Assert.DoesNotContain("Connection:", rule.HeadersText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Transfer-Encoding:", rule.HeadersText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Content-Length:", rule.HeadersText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, rule.HeadersText.Split("X-Multi:", StringSplitOptions.None).Length - 1);
            ServerResponse response = rule.CreateResponse(new ClientRequest
            {
                Method = "GET",
                Version = "HTTP/1.1",
            });
            Assert.Equal(new[] { "a", "b" }, response.Headers.GetHeaderValuesAsList("X-Multi"));
            Assert.Equal("4", response.ContentHeaders["Content-Length"]);
        }

        [Theory]
        [InlineData("chunked", "plain body")]
        [InlineData("chunked", "4\r\nbody\r\n0\r\n\r\n")]
        [InlineData(",", "plain body")]
        public void NonIdentityOrMalformedTransferEncoding_StaysOpaqueWithoutDechunking(
            string transferEncoding, string bodyText)
        {
            string headers = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nTransfer-Encoding: {transferEncoding}\r\n\r\n"));
            string body = Convert.ToBase64String(Encoding.ASCII.GetBytes(bodyText));
            AutoResponderFarxImportResult imported = ReadText(Farx(
                $"<ResponseRule Match=\"example.test/te\" Action=\"embedded\" Enabled=\"true\" " +
                $"Headers=\"{headers}\" Body=\"{body}\" />"));

            Assert.Empty(imported.Rules.Rules);
            AutoResponderFarxSourceEntry entry = Assert.Single(imported.Rules.Farx.Entries);
            Assert.Equal(AutoResponderFarxDisposition.Unsupported, entry.Disposition);
            Assert.Equal("farx.unsupported.transfer-encoding", entry.ReasonCode);
            Assert.Equal(body, entry.Body);
        }

        [Fact]
        public void HeadRepresentationLengthWithoutBody_StaysOpaqueRatherThanBecomingZero()
        {
            string headers = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 12\r\n\r\n"));
            AutoResponderFarxImportResult imported = ReadText(Farx(
                $"<ResponseRule Match=\"METHOD:HEAD example.test/path\" Action=\"embedded\" " +
                $"Enabled=\"true\" Headers=\"{headers}\" />"));

            Assert.Empty(imported.Rules.Rules);
            AutoResponderFarxEntryReport entry = Assert.Single(imported.Entries);
            Assert.Equal(AutoResponderFarxDisposition.Unsupported, entry.Disposition);
            Assert.Equal("farx.unsupported.head-representation-length", entry.ReasonCode);
            Assert.True(imported.Indeterminate);
        }

        [Fact]
        public void MalformedBase64_FailsTheWholeImport()
        {
            string xml = Farx(
                "<ResponseRule Match=\"example.test/one\" Action=\"*drop\" Enabled=\"true\" />" +
                "<ResponseRule Match=\"example.test/two\" Action=\"embedded\" Headers=\"!\" Enabled=\"true\" />");

            Assert.Throws<ArgumentException>(() => ReadText(xml));
        }

        [Fact]
        public void RegexOutsideTheBoundedSubset_StaysOpaque()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"regex:(?&lt;=unsafe)value\" Action=\"*drop\" Enabled=\"true\" />"));

            Assert.Empty(imported.Rules.Rules);
            Assert.Equal("farx.unsupported.regex", Assert.Single(imported.Entries).ReasonCode);
        }

        [Fact]
        public void RedirectWithCrLf_IsRejectedBeforeActionTrimming()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"example.test/redir\" " +
                "Action=\"  *redir:http://example.test/next&#xD;&#xA;\" Enabled=\"true\" />"));

            Assert.Empty(imported.Rules.Rules);
            AutoResponderFarxSourceEntry source = Assert.Single(imported.Rules.Farx.Entries);
            Assert.Contains("\r\n", source.Action, StringComparison.Ordinal);
            Assert.Equal("farx.unsupported.redirect", source.ReasonCode);
        }

        [Theory]
        [InlineData("*199")]
        [InlineData("*600")]
        public void StatusOutsideSupportedRange_StaysOpaque(string action)
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                $"<ResponseRule Match=\"example.test/status\" Action=\"{action}\" Enabled=\"true\" />"));

            Assert.Empty(imported.Rules.Rules);
            Assert.Equal("farx.unsupported.action", Assert.Single(imported.Entries).ReasonCode);
        }

        [Theory]
        [InlineData(204)]
        [InlineData(205)]
        [InlineData(304)]
        public void BodylessStatusWithBody_StaysOpaque(int status)
        {
            string headers = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} Status\r\n\r\n"));
            string body = Convert.ToBase64String(new byte[] { 1 });
            AutoResponderFarxImportResult imported = ReadText(Farx(
                $"<ResponseRule Match=\"example.test/bodyless\" Action=\"embedded\" Enabled=\"true\" " +
                $"Headers=\"{headers}\" Body=\"{body}\" />"));

            Assert.Empty(imported.Rules.Rules);
            Assert.Equal("farx.unsupported.bodyless-response", Assert.Single(imported.Entries).ReasonCode);
        }

        [Theory]
        [InlineData("<ResponseRule Match=\"x\" Action=\"*drop\"><Nested /></ResponseRule>")]
        [InlineData("</State></AutoResponder><Trailing />")]
        public void NestedOrTrailingXmlContent_FailsTheWholeImport(string content)
        {
            string xml = content.StartsWith("</State>", StringComparison.Ordinal)
                ? "<AutoResponder><State>" + content
                : "<AutoResponder><State>" + content + "</State></AutoResponder>";

            Exception failure = Record.Exception(() => ReadText(xml));

            Assert.True(failure is ArgumentException or XmlException, failure?.ToString());
        }

        [Fact]
        public void Dtd_IsProhibitedBeforeAnyRuleIsCreated()
        {
            const string xml =
                "<!DOCTYPE AutoResponder [<!ENTITY x \"example.test\">]>" +
                "<AutoResponder><State><ResponseRule Match=\"&x;\" Action=\"*drop\" /></State></AutoResponder>";

            Assert.Throws<XmlException>(() => ReadText(xml));
        }

        [Fact]
        public void EntryLimit_Accepts128AndRejects129()
        {
            string Rules(int count) => string.Concat(Enumerable.Range(0, count).Select(index =>
                $"<ResponseRule Match=\"example.test/{index}\" Action=\"*drop\" Enabled=\"false\" />"));

            Assert.Equal(128, ReadText(Farx(Rules(128))).Entries.Count);
            Assert.Throws<ArgumentException>(() => ReadText(Farx(Rules(129))));
        }

        [Fact]
        public void NonSeekableInputLimit_AcceptsExactlyFourMiBAndRejectsOneMoreByte()
        {
            const string Document =
                "<AutoResponder><State Enabled=\"false\" AcceptAllConnects=\"false\" " +
                "Fallthrough=\"true\" UseLatency=\"false\" /></AutoResponder>";
            byte[] prefix = Encoding.UTF8.GetBytes(Document);
            byte[] exact = new byte[MaximumFileBytes];
            prefix.CopyTo(exact, 0);
            Array.Fill(exact, (byte)' ', prefix.Length, exact.Length - prefix.Length);
            using var accepted = new ForwardOnlyStream(exact, 4093);

            Assert.Empty(AutoResponderFarxFileReader.Read(
                accepted, CancellationToken.None).Entries);

            byte[] over = new byte[MaximumFileBytes + 1];
            exact.CopyTo(over, 0);
            over[^1] = (byte)' ';
            using var refused = new ForwardOnlyStream(over, 4093);
            Assert.Throws<ArgumentException>(() =>
                AutoResponderFarxFileReader.Read(refused, CancellationToken.None));
        }

        [Fact]
        public void DecodedBodyLimit_AcceptsOneMiBAndRejectsOneMoreByte()
        {
            string headers = Convert.ToBase64String(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
            string Rule(byte[] body) =>
                $"<ResponseRule Match=\"example.test/body\" Action=\"embedded\" Enabled=\"true\" " +
                $"Headers=\"{headers}\" Body=\"{Convert.ToBase64String(body)}\" />";

            AutoResponderRule accepted = Assert.Single(
                ReadText(Farx(Rule(new byte[MaximumBodyBytes]))).Rules.Rules);
            Assert.Equal(MaximumBodyBytes, Convert.FromBase64String(accepted.BodyText).Length);
            Assert.Throws<ArgumentException>(() =>
                ReadText(Farx(Rule(new byte[MaximumBodyBytes + 1]))));
        }

        [Fact]
        public void DecodedHeaderLimit_Accepts64KiBAndRejectsOneMoreByte()
        {
            byte[] Headers(int bytes)
            {
                byte[] prefix = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX-Pad: ");
                byte[] suffix = Encoding.ASCII.GetBytes("\r\n\r\n");
                var result = new byte[bytes];
                prefix.CopyTo(result, 0);
                Array.Fill(result, (byte)'x', prefix.Length, bytes - prefix.Length - suffix.Length);
                suffix.CopyTo(result, bytes - suffix.Length);
                return result;
            }
            string Rule(byte[] headers) =>
                $"<ResponseRule Match=\"example.test/headers\" Action=\"embedded\" Enabled=\"true\" " +
                $"Headers=\"{Convert.ToBase64String(headers)}\" />";

            Assert.Single(ReadText(Farx(Rule(Headers(MaximumHeaderBytes)))).Rules.Rules);
            Assert.Throws<ArgumentException>(() =>
                ReadText(Farx(Rule(Headers(MaximumHeaderBytes + 1)))));
        }

        [Fact]
        public void NativeOutputLimit_AcceptsExactlyFourMiBAndRejectsOneMoreCharacter()
        {
            string fullBody = Convert.ToBase64String(new byte[MaximumBodyBytes]);
            AutoResponderRuleSet baselineSet = NativeOutputRules(fullBody, string.Empty, 0);
            string baseline = AutoResponderRules.Serialize(baselineSet);
            int remaining = MaximumFileBytes - baseline.Length;
            int thirdBytes = Math.Min(MaximumBodyBytes, (remaining / 4) * 3);
            string thirdBody = Convert.ToBase64String(new byte[thirdBytes]);
            string candidate = AutoResponderRules.Serialize(NativeOutputRules(fullBody, thirdBody, 0));
            while (candidate == null)
            {
                thirdBytes -= 3;
                thirdBody = Convert.ToBase64String(new byte[thirdBytes]);
                candidate = AutoResponderRules.Serialize(NativeOutputRules(fullBody, thirdBody, 0));
            }
            int padding = MaximumFileBytes - candidate.Length;

            string exact = AutoResponderRules.Serialize(
                NativeOutputRules(fullBody, thirdBody, padding));

            Assert.Equal(MaximumFileBytes, exact.Length);
            Assert.Null(AutoResponderRules.Serialize(
                NativeOutputRules(fullBody, thirdBody, padding + 1)));
        }

        [Fact]
        public void FarxOutputLimit_AcceptsExactlyFourMiBAndRejectsOneMoreCharacter()
        {
            string fullBody = Convert.ToBase64String(new byte[MaximumBodyBytes]);
            AutoResponderFarxExportResult baseline =
                AutoResponderFarxWriter.Plan(FarxOutputRules(fullBody, string.Empty, 0));
            int remaining = MaximumFileBytes - baseline.Content.Length;
            int thirdBytes = Math.Min(MaximumBodyBytes, (remaining / 4) * 3);
            string thirdBody = Convert.ToBase64String(new byte[thirdBytes]);
            AutoResponderFarxExportResult candidate =
                AutoResponderFarxWriter.Plan(FarxOutputRules(fullBody, thirdBody, 0));
            while (!candidate.CanPublish)
            {
                thirdBytes -= 3;
                thirdBody = Convert.ToBase64String(new byte[thirdBytes]);
                candidate = AutoResponderFarxWriter.Plan(FarxOutputRules(fullBody, thirdBody, 0));
            }
            int padding = MaximumFileBytes - candidate.Content.Length;

            AutoResponderFarxExportResult exact =
                AutoResponderFarxWriter.Plan(FarxOutputRules(fullBody, thirdBody, padding));
            AutoResponderFarxExportResult over =
                AutoResponderFarxWriter.Plan(FarxOutputRules(fullBody, thirdBody, padding + 1));

            Assert.True(exact.CanPublish);
            Assert.Equal(MaximumFileBytes, exact.Content.Length);
            Assert.False(over.CanPublish);
            Assert.Equal("farx.output-limit", over.FailureCode);
        }

        [Fact]
        public void ExactMatch_WithNormalizationDifferenceStaysOpaqueWithItsLiteral()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"EXACT:http://EXAMPLE.test:80/path\" Action=\"*drop\" Enabled=\"true\" />"));

            Assert.Empty(imported.Rules.Rules);
            AutoResponderFarxSourceEntry source = Assert.Single(imported.Rules.Farx.Entries);
            Assert.Equal("EXACT:http://EXAMPLE.test:80/path", source.Match);
            Assert.Equal(AutoResponderFarxDisposition.Unsupported, source.Disposition);
            Assert.Equal("farx.unsupported.exact-normalization", source.ReasonCode);
            Assert.True(imported.Indeterminate);
        }

        [Fact]
        public void AcceptAllConnects_IsPreservedAsMetadataButNeverAppliedOrExported()
        {
            const string xml =
                "<AutoResponder FiddlerVersion=\"6\"><State Enabled=\"true\" AcceptAllConnects=\"true\" " +
                "Fallthrough=\"true\" UseLatency=\"false\">" +
                "<ResponseRule Match=\"example.test\" Action=\"*drop\" Enabled=\"true\" />" +
                "</State></AutoResponder>";
            AutoResponderFarxImportResult imported = ReadText(xml);

            Assert.True(imported.Rules.Farx.AcceptAllConnects);
            string native = AutoResponderRules.Serialize(imported.Rules);
            Assert.True(new AutoResponderRules().StageImport(native).Farx.AcceptAllConnects);
            AutoResponderFarxExportResult exported = AutoResponderFarxWriter.Plan(imported.Rules);
            var document = new XmlDocument();
            document.LoadXml(Encoding.UTF8.GetString(exported.Content));
            Assert.Equal("false",
                document.SelectSingleNode("/AutoResponder/State")?.Attributes?["AcceptAllConnects"]?.Value);
        }

        [Fact]
        public void NativeCaseSensitiveNegative_BlocksFarxPublication()
        {
            var rule = new AutoResponderRule(
                "CaseSensitive", "*", 0, "", "", 0, matchMode: AutoResponderMatchMode.Not,
                action: AutoResponderAction.Drop);
            var set = new AutoResponderRuleSet([rule]);

            AutoResponderFarxExportResult exported = AutoResponderFarxWriter.Plan(set);

            Assert.False(exported.CanPublish);
            Assert.Null(exported.Content);
            Assert.Equal("farx.export.case-sensitive-negative", Assert.Single(exported.Entries).ReasonCode);
        }

        [Theory]
        [InlineData("http://example.test:80/api/*", "http://example.test/api/item", "http://example.test/other")]
        [InlineData("https://*.example.test:443/api/*", "https://one.example.test/api/item", "https://one.example.test/other")]
        [InlineData("https://example.test?x=*", "https://example.test/?x=1", "https://example.test/?y=1")]
        [InlineData("https://example.test#frag*", "https://example.test/#fragment", "https://example.test/#other")]
        public void NativeGlobExport_UsesTheSharedNormalizedCompiler(
            string pattern, string matching, string notMatching)
        {
            var native = new AutoResponderRule(
                pattern, "GET", 0, "", "", 0, action: AutoResponderAction.Drop);
            AutoResponderFarxExportResult exported =
                AutoResponderFarxWriter.Plan(new AutoResponderRuleSet([native]));

            Assert.True(exported.CanPublish);
            Assert.Equal(AutoResponderFarxDisposition.Converted, Assert.Single(exported.Entries).Disposition);
            XmlElement output = FirstRule(exported.Content);
            string regex = AutoResponderMatcher.CompileLegacyGlobRegex(pattern);
            Assert.Equal("METHOD:GET regex:" + regex,
                output.GetAttribute("Match"));
            using var stream = new MemoryStream(exported.Content);
            AutoResponderRule restored = Assert.Single(
                AutoResponderFarxFileReader.Read(stream, CancellationToken.None).Rules.Rules);
            Assert.True(native.Matches("GET", new Uri(matching)));
            Assert.True(restored.Matches("GET", new Uri(matching)));
            Assert.False(native.Matches("GET", new Uri(notMatching)));
            Assert.False(restored.Matches("GET", new Uri(notMatching)));

            var anyMethod = new AutoResponderRule(
                pattern, "*", 0, "", "", 0, action: AutoResponderAction.Drop);
            Assert.Equal("regex:" + regex, FirstRule(AutoResponderFarxWriter.Plan(
                new AutoResponderRuleSet([anyMethod])).Content).GetAttribute("Match"));
        }

        [Fact]
        public void NativeGlobExport_RefusesARegexOutsideTheFarxBound()
        {
            var native = new AutoResponderRule(
                "https://example.test/" + new string('a', 600), "GET", 0, "", "", 0,
                action: AutoResponderAction.Drop);

            AutoResponderFarxExportResult exported =
                AutoResponderFarxWriter.Plan(new AutoResponderRuleSet([native]));

            Assert.False(exported.CanPublish);
            AutoResponderFarxEntryReport entry = Assert.Single(exported.Entries);
            Assert.Equal(AutoResponderFarxDisposition.Unsupported, entry.Disposition);
            Assert.Equal("farx.export.glob-not-equivalent", entry.ReasonCode);
        }

        [Fact]
        public void RuleMovesPreserveOpaqueOrderAndEditsInvalidateOriginalActionText()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"example.test/a\" Action=\"*drop\" Enabled=\"true\" />" +
                "<ResponseRule Match=\"example.test/opaque\" Action=\"C:\\private\\opaque.dat\" Enabled=\"true\" />" +
                "<ResponseRule Match=\"example.test/b\" Action=\"*reset\" Enabled=\"true\" />"));
            var rules = new AutoResponderRules();
            rules.ApplyImport(imported.Rules);
            AutoResponderRule a = rules.Items[0];
            AutoResponderRule b = rules.Items[1];
            Assert.True(rules.Move([b], -1));
            var changed = new AutoResponderRule(
                b.Pattern, b.Method, 202, "X-Changed: yes", "", 0,
                matchMode: b.MatchMode, id: b.Id, matchComparison: b.MatchComparison);
            rules.Replace(rules.Items[0], changed);

            AutoResponderFarxExportResult exported = AutoResponderFarxWriter.Plan(rules.Published(out _));
            var document = new XmlDocument();
            document.LoadXml(Encoding.UTF8.GetString(exported.Content));
            XmlNodeList output = document.SelectNodes("/AutoResponder/State/ResponseRule");

            Assert.Equal(3, output.Count);
            Assert.Equal("example.test/b", output[0].Attributes?["Match"]?.Value);
            Assert.Equal("XMAT embedded response", output[0].Attributes?["Action"]?.Value);
            Assert.Equal("example.test/opaque", output[1].Attributes?["Match"]?.Value);
            Assert.Equal("false", output[1].Attributes?["Enabled"]?.Value);
            Assert.Equal("example.test/a", output[2].Attributes?["Match"]?.Value);
            Assert.Equal("*drop", output[2].Attributes?["Action"]?.Value);
            Assert.True(a.Enabled);
        }

        [Fact]
        public void RebuildsKeepMetadataButNeverRestoreStaleExecutableActions()
        {
            string responseHeaders = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nX-Source: one\r\n\r\n"));
            string xml =
                "<AutoResponder FiddlerVersion=\"6\"><State Enabled=\"true\" AcceptAllConnects=\"false\" " +
                "Fallthrough=\"true\" UseLatency=\"false\">" +
                "<ResponseRule Match=\"EXACT:http://example.test/source\" Action=\"Original description\" " +
                $"Comment=\"keep comment\" Latency=\"750\" Enabled=\"true\" Headers=\"{responseHeaders}\" />" +
                "</State></AutoResponder>";
            AutoResponderFarxImportResult imported = ReadText(xml);
            var rules = new AutoResponderRules();
            rules.ApplyImport(imported.Rules);

            rules.SetEnabled(rules.Items.ToArray(), false);
            XmlElement toggled = FirstRule(AutoResponderFarxWriter.Plan(rules.Published(out _)).Content);
            Assert.Equal(("Original description", "keep comment", "750", "false"),
                (toggled.GetAttribute("Action"), toggled.GetAttribute("Comment"),
                 toggled.GetAttribute("Latency"), toggled.GetAttribute("Enabled")));
            Assert.Equal(responseHeaders, toggled.GetAttribute("Headers"));

            AutoResponderRule original = rules.Items[0];
            var edited = new AutoResponderRule(
                original.Pattern, original.Method, 202, "X-Changed: yes", "", 0,
                matchMode: original.MatchMode, enabled: original.Enabled, id: original.Id,
                matchComparison: original.MatchComparison);
            rules.Replace(original, edited);
            AutoResponderFarxExportResult rebuilt = AutoResponderFarxWriter.Plan(rules.Published(out _));
            XmlElement rebuiltRule = FirstRule(rebuilt.Content);
            Assert.Equal(("Original description", "keep comment", "750", "false"),
                (rebuiltRule.GetAttribute("Action"), rebuiltRule.GetAttribute("Comment"),
                 rebuiltRule.GetAttribute("Latency"), rebuiltRule.GetAttribute("Enabled")));
            Assert.NotEqual(responseHeaders, rebuiltRule.GetAttribute("Headers"));
            Assert.Equal("false", rebuiltRule.OwnerDocument.SelectSingleNode(
                "/AutoResponder/State")?.Attributes?["UseLatency"]?.Value);
            using (var rebuiltStream = new MemoryStream(rebuilt.Content))
            {
                Assert.Equal(0, Assert.Single(AutoResponderFarxFileReader.Read(
                    rebuiltStream, CancellationToken.None).Rules.Rules).DelayMilliseconds);
            }

            rules.Add(new AutoResponderRule(
                "https://example.test/delayed", "GET", 200, "", "", 1,
                matchMode: AutoResponderMatchMode.Exact));
            AutoResponderFarxExportResult conflict = AutoResponderFarxWriter.Plan(rules.Published(out _));
            AutoResponderFarxEntryReport sourceReport = Assert.Single(
                conflict.Entries, entry => entry.OriginalIndex == 0);
            Assert.Equal(AutoResponderFarxDisposition.Approximated, sourceReport.Disposition);
            Assert.Equal("farx.export.inactive-latency-lost", sourceReport.ReasonCode);
            Assert.False(FirstRule(conflict.Content).HasAttribute("Latency"));

            var changedAction = new AutoResponderRule(
                edited.Pattern, edited.Method, 0, "", "", 0,
                matchMode: edited.MatchMode, enabled: edited.Enabled, id: edited.Id,
                action: AutoResponderAction.Drop, matchComparison: edited.MatchComparison);
            rules.Replace(rules.Items[0], changedAction);
            XmlElement actionRule = FirstRule(AutoResponderFarxWriter.Plan(rules.Published(out _)).Content);
            Assert.Equal("*drop", actionRule.GetAttribute("Action"));
            Assert.Equal("keep comment", actionRule.GetAttribute("Comment"));
            Assert.False(actionRule.HasAttribute("Headers"));
            Assert.False(actionRule.HasAttribute("Body"));
        }

        [Fact]
        public void OpaqueInactiveLatency_IsOmittedOnlyWhenTheOutputEnablesLatency()
        {
            string xml =
                "<AutoResponder><State Enabled=\"true\" AcceptAllConnects=\"false\" " +
                "Fallthrough=\"true\" UseLatency=\"false\">" +
                "<ResponseRule Match=\"example.test/opaque\" Action=\"C:\\private\\response.dat\" " +
                "Latency=\"750\" Enabled=\"true\" />" +
                "</State></AutoResponder>";
            AutoResponderFarxImportResult imported = ReadText(xml);
            var rules = new AutoResponderRules();
            rules.ApplyImport(imported.Rules);

            AutoResponderFarxExportResult unchanged = AutoResponderFarxWriter.Plan(rules.Published(out _));
            XmlElement unchangedOpaque = FirstRule(unchanged.Content);
            Assert.Equal("750", unchangedOpaque.GetAttribute("Latency"));
            Assert.Equal("false", unchangedOpaque.GetAttribute("Enabled"));
            Assert.Equal("false", unchangedOpaque.OwnerDocument.SelectSingleNode(
                "/AutoResponder/State")?.Attributes?["UseLatency"]?.Value);
            Assert.Equal("farx.unsupported.file-action", Assert.Single(unchanged.Entries).ReasonCode);

            rules.Add(new AutoResponderRule(
                "https://example.test/delayed", "GET", 200, "", "", 1,
                matchMode: AutoResponderMatchMode.Exact));
            AutoResponderFarxExportResult mixed = AutoResponderFarxWriter.Plan(rules.Published(out _));
            XmlElement mixedOpaque = FirstRule(mixed.Content);
            Assert.False(mixedOpaque.HasAttribute("Latency"));
            Assert.Equal("false", mixedOpaque.GetAttribute("Enabled"));
            Assert.Equal("true", mixedOpaque.OwnerDocument.SelectSingleNode(
                "/AutoResponder/State")?.Attributes?["UseLatency"]?.Value);
            AutoResponderFarxEntryReport loss = Assert.Single(
                mixed.Entries, entry => entry.OriginalIndex == 0);
            Assert.Equal(AutoResponderFarxDisposition.Unsupported, loss.Disposition);
            Assert.Equal("farx.export.inactive-latency-lost", loss.ReasonCode);
            Assert.Equal("750", imported.Rules.Farx.Entries[0].Latency);

            string activeXml = xml.Replace("UseLatency=\"false\"", "UseLatency=\"true\"",
                StringComparison.Ordinal);
            AutoResponderFarxExportResult active =
                AutoResponderFarxWriter.Plan(ReadText(activeXml).Rules);
            Assert.Equal("750", FirstRule(active.Content).GetAttribute("Latency"));
            Assert.Equal("farx.unsupported.file-action", Assert.Single(active.Entries).ReasonCode);
        }

        [Fact]
        public void EditedWildcard_ReexportsAsWildcardInsteadOfBroadRegex()
        {
            AutoResponderFarxImportResult imported = ReadText(Farx(
                "<ResponseRule Match=\"*\" Action=\"*drop\" Enabled=\"true\" />"));
            var rules = new AutoResponderRules();
            rules.ApplyImport(imported.Rules);
            rules.SetEnabled(rules.Items.ToArray(), false);

            AutoResponderFarxExportResult exported = AutoResponderFarxWriter.Plan(rules.Published(out _));
            var document = new XmlDocument();
            document.LoadXml(Encoding.UTF8.GetString(exported.Content));
            XmlElement rule = Assert.IsType<XmlElement>(
                document.SelectSingleNode("/AutoResponder/State/ResponseRule"));

            Assert.Equal("*", rule.GetAttribute("Match"));
            Assert.Equal("false", rule.GetAttribute("Enabled"));
        }

        private static AutoResponderFarxImportResult ReadFixture(string name)
        {
            Assembly assembly = typeof(AutoResponderFarxTests).Assembly;
            using Stream stream = assembly.GetManifestResourceStream(
                $"XMAT.Tests.Fixtures.Farx.{name}") ?? throw new InvalidOperationException(name);
            return AutoResponderFarxFileReader.Read(stream, CancellationToken.None);
        }

        private static AutoResponderFarxImportResult ReadText(string xml)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            return AutoResponderFarxFileReader.Read(stream, CancellationToken.None);
        }

        private static XmlElement FirstRule(byte[] farx)
        {
            var document = new XmlDocument();
            document.LoadXml(Encoding.UTF8.GetString(farx));
            return Assert.IsType<XmlElement>(
                document.SelectSingleNode("/AutoResponder/State/ResponseRule"));
        }

        private static string[] FarxMatches(byte[] farx)
        {
            var document = new XmlDocument();
            document.LoadXml(Encoding.UTF8.GetString(farx));
            return document.SelectNodes("/AutoResponder/State/ResponseRule").OfType<XmlElement>()
                .Select(rule => rule.GetAttribute("Match")).ToArray();
        }

        private static AutoResponderRuleSet NativeOutputRules(
            string fullBody, string thirdBody, int patternPadding) =>
            new(
            [
                OutputRule("https://example.test/one", fullBody),
                OutputRule("https://example.test/two", fullBody),
                OutputRule("https://example.test/three" + new string('p', patternPadding), thirdBody),
            ]);

        private static AutoResponderRuleSet FarxOutputRules(
            string fullBody, string thirdBody, int patternPadding) =>
            new(
            [
                OutputRule("https://example.test/one", fullBody, literalExact: true),
                OutputRule("https://example.test/two", fullBody, literalExact: true),
                OutputRule("https://example.test/three" + new string('p', patternPadding), thirdBody,
                    literalExact: true),
            ]);

        private static AutoResponderRule OutputRule(
            string pattern, string body, bool literalExact = false) =>
            new(pattern, "GET", 200, "", body, 0, bodyIsBase64: true,
                matchMode: AutoResponderMatchMode.Exact,
                matchComparison: literalExact
                    ? AutoResponderMatchComparison.Ordinal
                    : AutoResponderMatchComparison.Native);

        private static string Farx(string rules) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<AutoResponder FiddlerVersion=\"6.0\"><State Enabled=\"true\" AcceptAllConnects=\"false\" " +
            $"Fallthrough=\"true\" UseLatency=\"true\">{rules}</State></AutoResponder>";
    }
}
