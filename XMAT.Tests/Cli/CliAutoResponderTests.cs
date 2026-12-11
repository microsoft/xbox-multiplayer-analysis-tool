// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.IO.Compression;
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
            string file = Path.Combine(directory.Root, "drafts.json");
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
            string file = Path.Combine(directory.Root, "drafts.json");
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
            string rulesPath = Path.Combine(directory.Root, "rules.json");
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
            string rulesPath = Path.Combine(directory.Root, "valid.json");
            string invalidRulesPath = Path.Combine(directory.Root, "invalid.json");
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
            string rulesPath = Path.Combine(directory.Root, "oversized.json");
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

        // * matches any method in a rule, but a request has a method of its own: a test of * describes no request.
        [Theory]
        [InlineData("*")]
        [InlineData("G ET")]
        public void Parse_TestRejectsMethodsThatNoRequestHas(string method)
        {
            CliParseResult parsed = CliCommandLine.Parse(
                new[] { "autoresponder", "test", "rules.json", "--url", "http://127.0.0.1:9/", "--method", method });

            Assert.False(parsed.Succeeded);
            Assert.Equal("cli.usage.invalid-value", parsed.Error.Code);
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
