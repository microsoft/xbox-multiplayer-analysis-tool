// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Xml;
using XMAT.Cli;
using XMAT.Operations.Capabilities;
using XMAT.Tests.Proxy;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Cli
{
    [Collection(IsolatedProxyTests.Name)]
    public class CliAutoResponderTests
    {
        [Fact]
        public async Task ImportSaz_PreviewsThenPublishesOnlyDisabledRulesInFrameOrder()
        {
            using var directory = new CliTestDirectory();
            const string firstUrl = "http://127.0.0.1:9/private-canary";
            string input = ReplayCaptures.WriteSaz(directory.Root, "input.saz",
                new CapturedExchange("GET", firstUrl, ResponseHead: "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n", ResponseBody: [0, 255]),
                new CapturedExchange("POST", "http://127.0.0.1:9/two", "X-Request-Only: private-canary\r\n"));
            string file = Path.Join(directory.Root, "drafts.json");
            var preview = await Run("autoresponder", "import-saz", input);
            Assert.Equal(CliExitCodes.Success, preview.ExitCode);
            Assert.Equal(new[] { "input.saz" }, directory.Entries());
            using JsonDocument doc = JsonDocument.Parse(preview.Output);
            Assert.Equal(2, doc.RootElement.GetProperty("autoResponder").GetProperty("ruleCount").GetInt32());
            Assert.Equal(CliExitCodes.Usage, (await Run("autoresponder", "import-saz", input, "--out", file)).ExitCode);
            var saved = await Run("autoresponder", "import-saz", input, "--out", file, "--include-sensitive");
            Assert.Equal(CliExitCodes.Success, saved.ExitCode);
            Assert.DoesNotContain("private-canary", preview.Output + preview.Error + saved.Output + saved.Error);
            string json = File.ReadAllText(file);
            Assert.DoesNotContain("X-Request-Only", json);
            var rules = new AutoResponderRules();
            rules.Import(json);
            Assert.All(rules.Items, r => { Assert.False(r.Enabled); Assert.Equal(AutoResponderMatchMode.Exact, r.MatchMode); });
            Assert.Equal(new[] { "GET", "POST" }, rules.Items.Select(r => r.Method));
            Assert.Equal(firstUrl, rules.Items[0].Pattern);
            Assert.Equal("AP8=", rules.Items[0].BodyText);
            Assert.Null(rules.Match("GET", new Uri(firstUrl)));
            Assert.Equal(CliExitCodes.Conflict,
                (await Run("autoresponder", "import-saz", input, "--out", file, "--include-sensitive")).ExitCode);
            Assert.Equal(json, File.ReadAllText(file));
        }

        [Theory]
        [InlineData("Content-Length: 7", false)]
        [InlineData("X-XMAT-Response-Body-Not-Kept: unknown", false)]
        [InlineData("Content-Length: 0", true)]
        public async Task ImportSaz_OneIncompleteResponseRefusesWholeFile(string field, bool sanitizedOmission)
        {
            using var directory = new CliTestDirectory();
            string input = ReplayCaptures.WriteSaz(directory.Root, "input.saz",
                new CapturedExchange("GET", "http://127.0.0.1:9/ok"),
                new CapturedExchange("GET", "http://127.0.0.1:9/private-canary", ResponseHead: $"HTTP/1.1 200 OK\r\n{field}\r\n"));
            if (sanitizedOmission)
            {
                using var archive = ZipFile.Open(input, ZipArchiveMode.Update);
                var meta = archive.GetEntry("raw/0002_m.xml");
                string text;
                using (var reader = new StreamReader(meta.Open())) text = reader.ReadToEnd();
                meta.Delete();
                using var writer = new StreamWriter(archive.CreateEntry("raw/0002_m.xml").Open());
                writer.Write(text.Replace("<SessionFlags>", "<SessionFlags><SessionFlag N=\"x-xmat-response-body-omitted\" V=\"uninspectable\"/>"));
            }
            string file = Path.Join(directory.Root, "drafts.json");
            var result = await Run("autoresponder", "import-saz", input, "--out", file, "--include-sensitive");
            Assert.Equal(CliExitCodes.InvalidInput, result.ExitCode);
            Assert.Equal(new[] { "input.saz" }, directory.Entries());
            Assert.DoesNotContain("private-canary", result.Output + result.Error);
        }

        [Fact]
        public async Task ValidateAndTest_ReadRulesOfflineAndDoNotExposeInputs()
        {
            using var directory = new CliTestDirectory();
            const string privateMarker = "private-pattern-and-body-canary";
            string rulesPath = Path.Join(directory.Root, "rules.json");
            string target = "http://127.0.0.1:53129/" + privateMarker;
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(target, "GET", 503, "", privateMarker, 0));
            File.WriteAllText(rulesPath, rules.Export(), new UTF8Encoding(false));

            var validate = await Run("autoresponder", "validate", rulesPath);
            var test = await Run(
                "autoresponder", "test", rulesPath, "--url", target, "--method", "GET");

            Assert.Equal(CliExitCodes.Success, validate.ExitCode);
            Assert.Equal(CliExitCodes.Success, test.ExitCode);
            using JsonDocument validateJson = JsonDocument.Parse(validate.Output);
            using JsonDocument testJson = JsonDocument.Parse(test.Output);
            Assert.Equal(1, validateJson.RootElement.GetProperty("autoResponder").GetProperty("ruleCount").GetInt32());
            JsonElement result = testJson.RootElement.GetProperty("autoResponder");
            Assert.Equal("test", result.GetProperty("operation").GetString());
            Assert.Equal(1, result.GetProperty("matchedRuleIndex").GetInt32());
            Assert.Equal(503, result.GetProperty("responseStatus").GetInt32());
            Assert.Equal("respond", result.GetProperty("action").GetString());
            Assert.DoesNotContain(privateMarker, validate.Output + validate.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(privateMarker, test.Output + test.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(rulesPath, validate.Output + validate.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(rulesPath, test.Output + test.Error, StringComparison.Ordinal);
            Assert.Equal(new[] { "rules.json" }, directory.Entries());
        }

        [Fact]
        public async Task TestSaz_ReportsFirstMatchPerFrameWithoutSendingOrChangingEitherFile()
        {
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync();
            const string marker = "offline-only-canary";
            string url = origin.Url("/" + marker);
            string saz = ReplayCaptures.WriteSaz(directory.Root, "input.saz",
                new CapturedExchange("POST", url, "X-Test: " + marker + "\r\n", Encoding.UTF8.GetBytes(marker)),
                new CapturedExchange("GET", url));
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(url, "POST", 502, "", marker, 0, enabled: false));
            rules.Add(new AutoResponderRule(url, "POST", 429, "", marker, 0));
            rules.Add(new AutoResponderRule(url, "POST", 503, "", marker, 0));
            string file = Path.Join(directory.Root, "rules.json");
            File.WriteAllText(file, rules.Export());
            string rulesHash = CliAssert.Sha256(file), sazHash = CliAssert.Sha256(saz);

            var run = await XmatProcess.RunAsync(directory.Root, "autoresponder", "test", "rules.json", "--saz", "input.saz");

            CliAssert.ExitCode(0, run);
            var result = run.Json().GetProperty("autoResponder");
            Assert.Equal("test-saz", result.GetProperty("operation").GetString());
            Assert.Collection(result.GetProperty("sessions").EnumerateArray(),
                hit =>
                {
                    Assert.Equal(2, hit.GetProperty("matchedRuleIndex").GetInt32());
                    Assert.Equal(429, hit.GetProperty("responseStatus").GetInt32());
                    Assert.Equal("respond", hit.GetProperty("action").GetString());
                },
                miss =>
                {
                    Assert.Equal(JsonValueKind.Null, miss.GetProperty("matchedRuleIndex").ValueKind);
                    Assert.Equal(JsonValueKind.Null, miss.GetProperty("responseStatus").ValueKind);
                    Assert.Equal("passthrough", miss.GetProperty("action").GetString());
                });
            Assert.DoesNotContain(marker, run.Stdout + run.Stderr);
            Assert.DoesNotContain(directory.Root, run.Stdout + run.Stderr);
            Assert.Empty(origin.Requests);
            Assert.Equal(rulesHash, CliAssert.Sha256(file));
            Assert.Equal(sazHash, CliAssert.Sha256(saz));
            Assert.Equal(new[] { "input.saz", "rules.json" }, directory.Entries());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TestSaz_RejectsInvalidOrOverLimitArchivesWithoutPartialResults(bool overLimit)
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "rules.json");
            File.WriteAllText(path, new AutoResponderRules().Export());
            var get = new CapturedExchange("GET", "http://127.0.0.1:9/private-canary");
            string saz = ReplayCaptures.WriteSaz(directory.Root, "input.saz", overLimit
                ? Enumerable.Repeat(get, 129).ToArray() : new[] { get, get with { Method = "CONNECT" } });

            var run = await Run("autoresponder", "test", path, "--saz", saz);
            Assert.Equal(CliExitCodes.InvalidInput, run.ExitCode);
            Assert.Contains("autoresponder.test.archive-invalid", run.Output);
            Assert.DoesNotContain("private-canary", run.Output + run.Error);
            using var doc = JsonDocument.Parse(run.Output);
            Assert.False(doc.RootElement.GetProperty("autoResponder").TryGetProperty("sessions", out _));
        }

        [Theory]
        [InlineData("--method", "POST")]
        [InlineData("--url", "http://127.0.0.1:9/private-canary")]
        public void TestSaz_DoesNotAcceptSingleRequestOverrides(string option, string value)
        {
            var parsed = CliCommandLine.Parse(new[] { "autoresponder", "test", "rules.json", "--saz", "input.saz", option, value });
            Assert.False(parsed.Succeeded);
            Assert.DoesNotContain("private-canary", parsed.Error.Message);
        }

        [Fact]
        public async Task Test_UnmatchedAndInvalidRuleFileAreReportedWithoutLeakingContent()
        {
            using var directory = new CliTestDirectory();
            string rulesPath = Path.Join(directory.Root, "valid.json");
            string invalidRulesPath = Path.Join(directory.Root, "invalid.json");
            File.WriteAllText(rulesPath, new AutoResponderRules().Export());
            File.WriteAllText(invalidRulesPath, "{\"secret\":\"rule-file-canary\"}");

            var unmatched = await Run(
                "autoresponder", "test", rulesPath, "--url", "http://127.0.0.1:53130/no-match");
            var invalid = await Run("autoresponder", "validate", invalidRulesPath);

            Assert.Equal(CliExitCodes.Success, unmatched.ExitCode);
            using JsonDocument unmatchedJson = JsonDocument.Parse(unmatched.Output);
            Assert.Equal(JsonValueKind.Null,
                unmatchedJson.RootElement.GetProperty("autoResponder").GetProperty("matchedRuleIndex").ValueKind);
            Assert.Equal(CliExitCodes.InvalidInput, invalid.ExitCode);
            Assert.DoesNotContain("rule-file-canary", invalid.Output + invalid.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(invalidRulesPath, invalid.Output + invalid.Error, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Test_TerminalActionIsReportedWithoutResponseStatusOrInputLeak()
        {
            using var directory = new CliTestDirectory();
            const string privateMarker = "terminal-action-canary";
            string target = "http://127.0.0.1:53131/" + privateMarker;
            string path = Path.Join(directory.Root, "rules.json");
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(target, "GET", 0, "", "", 0, action: AutoResponderAction.Reset));
            File.WriteAllText(path, rules.Export(), new UTF8Encoding(false));

            var result = await Run("autoresponder", "test", path, "--url", target);

            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            using JsonDocument json = JsonDocument.Parse(result.Output);
            JsonElement responder = json.RootElement.GetProperty("autoResponder");
            Assert.Equal(1, responder.GetProperty("matchedRuleIndex").GetInt32());
            Assert.Equal("reset", responder.GetProperty("action").GetString());
            Assert.Equal(JsonValueKind.Null, responder.GetProperty("responseStatus").ValueKind);
            Assert.DoesNotContain(privateMarker, result.Output + result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(path, result.Output + result.Error, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Validate_RejectsRuleFilesOverFourMiB()
        {
            using var directory = new CliTestDirectory();
            string rulesPath = Path.Join(directory.Root, "oversized.json");
            File.WriteAllBytes(rulesPath, new byte[4 * 1024 * 1024 + 1]);

            var result = await Run("autoresponder", "validate", rulesPath);

            Assert.Equal(CliExitCodes.InvalidInput, result.ExitCode);
            Assert.Contains("autoresponder.rules.invalid", result.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(rulesPath, result.Output + result.Error, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Test_LocalMissHasAStatusButNoRuleAndDoesNotEchoTheUrl()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "rules.json");
            File.WriteAllText(path, """{"version":2,"unmatched":"local404","rules":[]}""");
            var result = await Run("autoresponder", "test", path, "--url", "http://127.0.0.1:9/private-canary");
            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            using var json = JsonDocument.Parse(result.Output);
            JsonElement report = json.RootElement.GetProperty("autoResponder");
            Assert.Equal(404, report.GetProperty("responseStatus").GetInt32());
            Assert.Equal(JsonValueKind.Null, report.GetProperty("matchedRuleIndex").ValueKind);
            Assert.DoesNotContain("private-canary", result.Output + result.Error);
            Assert.Equal(new[] { "rules.json" }, directory.Entries());
        }

        [Theory]
        [InlineData("file:///C:/sensitive")]
        [InlineData("https://user:password@example.test/path")]
        [InlineData("https://example.test/path#fragment")]
        public void Parse_TestRejectsNonHttpOrCredentialBearingUrls(string url)
        {
            CliParseResult parsed = CliCommandLine.Parse(
                new[] { "autoresponder", "test", "rules.json", "--url", url });

            Assert.False(parsed.Succeeded);
            Assert.Equal("cli.usage.invalid-value", parsed.Error.Code);
            Assert.DoesNotContain(url, parsed.Error.Message, StringComparison.Ordinal);
        }

        // * describes no request, and CONNECT is outside AutoResponder's intercepted HTTP scope.
        [Theory]
        [InlineData("*")]
        [InlineData("CONNECT")]
        [InlineData("G ET")]
        public void Parse_TestRejectsMethodsThatNoRequestHas(string method)
        {
            CliParseResult parsed = CliCommandLine.Parse(
                new[] { "autoresponder", "test", "rules.json", "--url", "http://127.0.0.1:9/", "--method", method });

            Assert.False(parsed.Succeeded);
            Assert.Equal("cli.usage.invalid-value", parsed.Error.Code);
        }

        [Fact]
        public async Task FarxImportAndExport_PreviewThenPublishWithoutExposingRules()
        {
            using var directory = new CliTestDirectory();
            string input = Path.Join(directory.Root, "input.farx");
            CopyFixture("fiddler-export.farx", input);
            string inputHash = CliAssert.Sha256(input);
            string jsonPath = Path.Join(directory.Root, "rules.json");
            string farxPath = Path.Join(directory.Root, "roundtrip.farx");

            var importPreview = await Run("autoresponder", "import", input);
            Assert.Equal(CliExitCodes.Success, importPreview.ExitCode);
            using (JsonDocument json = JsonDocument.Parse(importPreview.Output))
            {
                JsonElement responder = json.RootElement.GetProperty("autoResponder");
                Assert.Equal("preview-import-farx", responder.GetProperty("operation").GetString());
                JsonElement farx = responder.GetProperty("farx");
                Assert.Equal(20, farx.GetProperty("entryCount").GetInt32());
                Assert.Equal(6, farx.GetProperty("converted").GetInt32());
                Assert.Equal(2, farx.GetProperty("approximated").GetInt32());
                Assert.Equal(12, farx.GetProperty("unsupported").GetInt32());
                Assert.True(farx.GetProperty("indeterminate").GetBoolean());
                Assert.False(farx.GetProperty("published").GetBoolean());
            }
            Assert.Equal(new[] { "input.farx" }, directory.Entries());

            var imported = await Run(
                "autoresponder", "import", input, "--out", jsonPath, "--include-sensitive");
            Assert.Equal(CliExitCodes.Success, imported.ExitCode);
            Assert.True(File.Exists(jsonPath));
            Assert.Contains("\"version\": 4", File.ReadAllText(jsonPath), StringComparison.Ordinal);
            var indeterminate = await Run(
                "autoresponder", "test", jsonPath,
                "--url", "http://example.test/embedded-json", "--method", "GET");
            Assert.Equal(CliExitCodes.Success, indeterminate.ExitCode);
            using (JsonDocument json = JsonDocument.Parse(indeterminate.Output))
                Assert.Equal("indeterminate",
                    json.RootElement.GetProperty("autoResponder").GetProperty("verdict").GetString());
            string capturePath = Path.Join(directory.Root, "blocked.xmatcap");
            var blocked = await Run(
                "capture", "--port", "53191", "--duration-seconds", "1", "--out", capturePath,
                "--autoresponder", jsonPath);
            Assert.Equal(CliExitCodes.InvalidInput, blocked.ExitCode);
            Assert.False(File.Exists(capturePath));

            var exportPreview = await Run("autoresponder", "export", "--rules", jsonPath);
            Assert.Equal(CliExitCodes.Success, exportPreview.ExitCode);
            Assert.False(File.Exists(farxPath));
            var exported = await Run(
                "autoresponder", "export", jsonPath, "--out", farxPath, "--include-sensitive");
            Assert.Equal(CliExitCodes.Success, exported.ExitCode);
            var document = new XmlDocument();
            document.Load(farxPath);
            Assert.Equal("false", document.SelectSingleNode("/AutoResponder/State")?.Attributes?["Enabled"]?.Value);
            Assert.Equal(CliExitCodes.Conflict,
                (await Run("autoresponder", "export", jsonPath, "--out", farxPath,
                    "--include-sensitive")).ExitCode);
            Assert.DoesNotContain("example.test", importPreview.Output + importPreview.Error +
                imported.Output + imported.Error + indeterminate.Output + indeterminate.Error +
                blocked.Output + blocked.Error + exportPreview.Output + exportPreview.Error +
                exported.Output + exported.Error, StringComparison.Ordinal);
            Assert.Equal(inputHash, CliAssert.Sha256(input));
        }

        [Fact]
        public async Task FarxImport_RealCliChildReportsTheSharedConversion()
        {
            using var directory = new CliTestDirectory();
            CopyFixture("fiddler-export.farx", Path.Join(directory.Root, "input.farx"));

            var run = await XmatProcess.RunAsync(
                directory.Root, "autoresponder", "import", "input.farx");

            CliAssert.ExitCode(CliExitCodes.Success, run);
            JsonElement farx = run.Json().GetProperty("autoResponder").GetProperty("farx");
            Assert.Equal((20, 6, 2, 12),
                (farx.GetProperty("entryCount").GetInt32(),
                 farx.GetProperty("converted").GetInt32(),
                 farx.GetProperty("approximated").GetInt32(),
                 farx.GetProperty("unsupported").GetInt32()));
            Assert.DoesNotContain("example.test", run.Stdout + run.Stderr, StringComparison.Ordinal);
            Assert.Equal(new[] { "input.farx" }, directory.Entries());
        }

        [Fact]
        public void Parse_RulesAliasRejectsDuplicateSelectors()
        {
            Assert.True(CliCommandLine.Parse(
                new[] { "autoresponder", "validate", "--rules", "rules.json" }).Succeeded);
            Assert.False(CliCommandLine.Parse(
                new[] { "autoresponder", "test", "rules.json", "--rules", "other.json",
                    "--url", "http://127.0.0.1/" }).Succeeded);
            Assert.False(CliCommandLine.Parse(
                new[] { "capture", "--port", "1", "--duration-seconds", "1", "--out", "a.xmatcap",
                    "--autoresponder", "a.json", "--rules", "b.json" }).Succeeded);
        }

        [Fact]
        public async Task FarxExport_PreviewsUnrepresentableNativeMatcherButBlocksPublication()
        {
            using var directory = new CliTestDirectory();
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(
                "CaseSensitive", "*", 0, "", "", 0,
                matchMode: AutoResponderMatchMode.Not, action: AutoResponderAction.Drop));
            string input = Path.Join(directory.Root, "rules.json");
            string output = Path.Join(directory.Root, "rules.farx");
            File.WriteAllText(input, rules.Export());

            var preview = await Run("autoresponder", "export", input);
            Assert.Equal(CliExitCodes.Success, preview.ExitCode);
            using (JsonDocument json = JsonDocument.Parse(preview.Output))
            {
                JsonElement farx = json.RootElement.GetProperty("autoResponder").GetProperty("farx");
                Assert.Equal(1, farx.GetProperty("unsupported").GetInt32());
                Assert.Equal(1,
                    farx.GetProperty("reasons").GetProperty("farx.export.case-sensitive-negative").GetInt32());
            }

            var publish = await Run(
                "autoresponder", "export", input, "--out", output, "--include-sensitive");
            Assert.Equal(CliExitCodes.InvalidInput, publish.ExitCode);
            Assert.False(File.Exists(output));
        }

        [Theory]
        [InlineData(AutoResponderMatchMode.Contains, " *")]
        [InlineData(AutoResponderMatchMode.Contains, " NOT:x")]
        [InlineData(AutoResponderMatchMode.Contains, "api ")]
        [InlineData(AutoResponderMatchMode.Contains, "NOT:x")]
        [InlineData(AutoResponderMatchMode.Contains, "*")]
        [InlineData(AutoResponderMatchMode.Contains, "regex:^x")]
        [InlineData(AutoResponderMatchMode.Contains, "EXACT:http://example.test/")]
        [InlineData(AutoResponderMatchMode.Contains, "METHOD:GET x")]
        [InlineData(AutoResponderMatchMode.Contains, "{\"matches\":[]}")]
        [InlineData(AutoResponderMatchMode.Not, "x ")]
        [InlineData(AutoResponderMatchMode.Exact, "http://EXAMPLE.test:80/path")]
        public async Task FarxExportChildProcess_UnsupportedMatcherWritesNothing(
            AutoResponderMatchMode mode, string pattern)
        {
            using var directory = new CliTestDirectory();
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(
                pattern, "*", 0, "", "", 0, matchMode: mode,
                action: AutoResponderAction.Drop,
                matchComparison: mode == AutoResponderMatchMode.Exact
                    ? AutoResponderMatchComparison.Ordinal
                    : AutoResponderMatchComparison.OrdinalIgnoreCase));
            string input = Path.Join(directory.Root, "rules.json");
            string output = Path.Join(directory.Root, "rules.farx");
            File.WriteAllText(input, rules.Export());

            XmatRun preview = await XmatProcess.RunAsync(
                directory.Root, "autoresponder", "export", "rules.json");
            CliAssert.ExitCode(CliExitCodes.Success, preview);
            JsonElement farx = preview.Json().GetProperty("autoResponder").GetProperty("farx");
            Assert.Equal(1, farx.GetProperty("unsupported").GetInt32());
            Assert.Equal(1,
                farx.GetProperty("reasons").GetProperty("farx.export.match-not-equivalent").GetInt32());

            XmatRun publish = await XmatProcess.RunAsync(
                directory.Root, "autoresponder", "export", "rules.json",
                "--out", "rules.farx", "--include-sensitive");
            CliAssert.ExitCode(CliExitCodes.InvalidInput, publish);
            Assert.False(File.Exists(output));
        }

        [Fact]
        public async Task SourceEnabledApproximation_BlocksUnattendedCaptureUntilReview()
        {
            using var directory = new CliTestDirectory();
            string farx = Path.Join(directory.Root, "approximation.farx");
            string rules = Path.Join(directory.Root, "rules.json");
            File.WriteAllText(farx,
                "<AutoResponder><State Enabled=\"true\" AcceptAllConnects=\"false\" " +
                "Fallthrough=\"true\" UseLatency=\"false\">" +
                "<ResponseRule Match=\"example.test/status\" Action=\"*404\" Enabled=\"true\" />" +
                "</State></AutoResponder>");
            Assert.Equal(CliExitCodes.Success, (await Run(
                "autoresponder", "import", farx, "--out", rules, "--include-sensitive")).ExitCode);

            var preview = await Run(
                "autoresponder", "test", rules, "--url", "http://example.test/status");
            using (JsonDocument json = JsonDocument.Parse(preview.Output))
                Assert.Equal("indeterminate",
                    json.RootElement.GetProperty("autoResponder").GetProperty("verdict").GetString());

            string capture = Path.Join(directory.Root, "blocked.xmatcap");
            var blocked = await Run(
                "capture", "--port", "53192", "--duration-seconds", "1", "--out", capture,
                "--autoresponder", rules);
            Assert.Equal(CliExitCodes.InvalidInput, blocked.ExitCode);
            Assert.False(File.Exists(capture));
        }

        [Fact]
        public void Capability_IsSupportedAndAdvertisesTheOfflineOperation()
        {
            Capability capability = Assert.Single(
                CapabilityRegistry.All,
                item => item.Id == "autoresponder.rules.offline");

            Assert.Equal(CapabilityStatus.Supported, capability.Status);
            Assert.Equal(
                "XMAT.Operations.AutoResponder.AutoResponderRulesOperation",
                capability.Operation);
            Assert.Equal(
                new[]
                {
                    "autoresponder validate RULES_FILE",
                    "autoresponder test RULES_FILE --url URL [--method METHOD]",
                    "autoresponder test RULES_FILE --saz INPUT.saz",
                    "autoresponder validate --rules RULES_FILE",
                    "autoresponder test --rules RULES_FILE --url URL [--method METHOD]",
                    "autoresponder test --rules RULES_FILE --saz INPUT.saz",
                },
                capability.CliRoutes);
        }

        [Fact]
        public void FarxCapability_AdvertisesSharedImportAndExport()
        {
            Capability capability = Assert.Single(
                CapabilityRegistry.All,
                item => item.Id == "autoresponder.rules.farx");

            Assert.Equal(CapabilityStatus.Supported, capability.Status);
            Assert.Equal("XMAT.Operations.AutoResponder.AutoResponderFarxOperation", capability.Operation);
            Assert.Equal(
                new[]
                {
                    "autoresponder import INPUT.farx [--out FILE.json --include-sensitive]",
                    "autoresponder export RULES_FILE [--out FILE.farx --include-sensitive]",
                    "autoresponder export --rules RULES_FILE [--out FILE.farx --include-sensitive]",
                },
                capability.CliRoutes);
        }

        [Fact]
        public void CaptureCapability_AdvertisesLoadingRulesBeforeForegroundCapture()
        {
            Capability capability = Assert.Single(
                CapabilityRegistry.All,
                item => item.Id == "capture.auto-responder");

            Assert.Equal(CapabilityStatus.Supported, capability.Status);
            Assert.Equal(
                "XMAT.Operations.Captures.CaptureProxyOperation",
                capability.Operation);
            Assert.Contains(
                "capture --port N --duration-seconds N --out FILE --autoresponder RULES_FILE",
                capability.CliRoutes);
            Assert.Contains(
                "capture --port N --duration-seconds N --out FILE --rules RULES_FILE",
                capability.CliRoutes);
        }

        private static void CopyFixture(string name, string destination)
        {
            using Stream source = typeof(CliAutoResponderTests).Assembly.GetManifestResourceStream(
                $"XMAT.Tests.Fixtures.Farx.{name}") ?? throw new InvalidOperationException(name);
            using FileStream output = File.Create(destination);
            source.CopyTo(output);
        }

        private static async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
        {
            using var output = new MemoryStream();
            using var error = new StringWriter();
            int exitCode = await CliApplication.RunAsync(args, new CliConsole(output, error));
            return (exitCode, Encoding.UTF8.GetString(output.ToArray()), error.ToString());
        }
    }
}
