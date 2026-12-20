// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using XMAT.Cli;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.SharedInterfaces;
using XMAT.Tests.Proxy;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using CaptureProxyResult = XMAT.Operations.Captures.CaptureProxyResult;

namespace XMAT.Tests.Cli
{
    [Collection(IsolatedProxyTests.Name)]
    public class XmatCaptureTests
    {
        private const int DocumentedBreakpointPlanMaximumBytes = 262_144;
        private const int OversizedBreakpointPlanBytes = 262_145;
        // The capture starts at readiness and must outlive two bounded requests plus shutdown margin.
        private const string TrafficCaptureDurationSeconds = "75";
        private static readonly TimeSpan TrafficRequestTimeout = TimeSpan.FromSeconds(30);

        [Theory]
        [InlineData("--shape secret-canary", "cli.usage.invalid-value", "--shape")]
        [InlineData("--shape off --down-kbps 1000", "cli.usage.invalid-value", "--down-kbps")]
        [InlineData("--shape-profile secret-canary --up-kbps 100", "cli.usage.invalid-value", "--shape-profile")]
        [InlineData("--body-timeout-seconds 1801", "cli.usage.invalid-value", "--body-timeout-seconds")]
        [InlineData("--listen secret-canary", "cli.usage.invalid-value", "--listen")]
        [InlineData("--listen 0.0.0.0 --break-request http://127.0.0.1/secret-canary", "cli.usage.invalid-value", "--break-request")]
        [InlineData("--break-mock-response secret-canary", "cli.usage.invalid-value", "--autoresponder")]
        [InlineData("--break-request secret-canary --break-mock-response secret-canary", "cli.usage.invalid-value", "--break-mock-response")]
        [InlineData("--autoresponder rules.json --listen 0.0.0.0 --break-mock-response secret-canary", "cli.usage.invalid-value", "--listen")]
        [InlineData("--listen 0.0.0.0 --break-origin-response secret-canary", "cli.usage.invalid-value", "--listen")]
        [InlineData("--break-origin-response secret-canary --break-request secret-canary", "cli.usage.invalid-value", "--break-origin-response")]
        [InlineData(
            "--upstream-proxy http://gateway.test:8080 --break-request secret-canary",
            "cli.usage.invalid-value",
            "--break-request")]
        [InlineData(
            "--breakpoints plan.json --break-request secret-canary",
            "cli.usage.invalid-value",
            "--breakpoints")]
        [InlineData(
            "--breakpoints plan.json --break-mock-response secret-canary",
            "cli.usage.invalid-value",
            "--breakpoints")]
        [InlineData(
            "--breakpoints plan.json --break-origin-response secret-canary",
            "cli.usage.invalid-value",
            "--breakpoints")]
        [InlineData("--latency-ms 50 --jitter-ms 60", "cli.usage.invalid-value", "--jitter-ms")]
        [InlineData("--down-kbps 1000001", "cli.usage.invalid-value", "--down-kbps")]
        [InlineData("--gateway-timeout-seconds 10", "cli.usage.invalid-value", "--gateway-timeout-seconds")]
        public void InvalidCaptureOptionsAreDataFreeAndCannotStartAListener(string options, string code, string option)
        {
            CliParseResult result = CliCommandLine.Parse(
                ("capture --port 8888 --duration-seconds 10 --out capture.xmatcap " + options).Split(' '));
            Assert.False(result.Succeeded);
            Assert.Equal(code, result.Error.Code);
            Assert.Contains(option, result.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-canary", result.Error.Message);
        }

        [Fact]
        public void UpstreamGatewayExactLoopbackUrlRefusalNamesTheMatchRuleAlternative()
        {
            CliParseResult result = CliCommandLine.Parse(
            [
                "capture",
                "--port", "8888",
                "--duration-seconds", "10",
                "--out", "capture.xmatcap",
                "--upstream-proxy", "http://gateway.test:8080",
                "--break-request", "secret-canary",
            ]);

            Assert.False(result.Succeeded);
            Assert.Contains("Exact loopback URL", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("--breakpoints", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("anyHttpOrigin", result.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-canary", result.Error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void BreakpointPlanFileIsAcceptedWithoutReadingItDuringParsing()
        {
            CliParseResult result = CliCommandLine.Parse(
                "capture --port 8888 --duration-seconds 10 --out capture.xmatcap --breakpoints plan.json".Split(' '));

            Assert.True(result.Succeeded);
            Assert.NotNull(result.Request);
            Assert.Equal("plan.json", result.Request.BreakpointPlanPath);
            Assert.Null(result.Request.BreakpointUrl);
        }

        [Fact]
        public void BreakpointPlanFileUsesVersionedStrictJsonAndCompilesOnce()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "breakpoints.json");
            File.WriteAllText(
                path,
                """
                {
                  "version": 1,
                  "scope": "anyHttpOrigin",
                  "checkpoint": {
                    "matcher": {
                      "pattern": "https://api.example.test/items?mode=full",
                      "method": "POST",
                      "mode": "exact",
                      "comparison": "native"
                    },
                    "stages": "request, forwardedResponse",
                    "statusCodes": [200, 201]
                  }
                }
                """);

            OperationResult<BreakpointPlan> result = BreakpointPlanFileReader.Read(path, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(BreakpointTargetScope.AnyHttpOrigin, result.Value.Scope);
            Assert.Equal(
                BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse,
                result.Value.Stages);
            Assert.Equal([200, 201], result.Value.StatusCodes.Order());
            Assert.True(result.Value.MatchesRequest("POST", new("https://api.example.test/items?mode=full")));
        }

        [Fact]
        public void BreakpointPlanFileAccepts262144BytesAndRejects262145()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "breakpoints.json");
            File.WriteAllBytes(path, PaddedBreakpointPlan(DocumentedBreakpointPlanMaximumBytes));

            OperationResult<BreakpointPlan> accepted = BreakpointPlanFileReader.Read(path, CancellationToken.None);

            Assert.True(accepted.Succeeded);

            File.WriteAllBytes(path, PaddedBreakpointPlan(OversizedBreakpointPlanBytes));
            OperationResult<BreakpointPlan> refused = BreakpointPlanFileReader.Read(path, CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, refused.Outcome);
            Assert.Equal(BreakpointPlanFileReader.UnreadableCode, Assert.Single(refused.Diagnostics).Code);
        }

        [Fact]
        public void BreakpointPlanFileRejectsUnknownJsonWithoutEchoingItsContent()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "breakpoints.json");
            File.WriteAllText(
                path,
                """
                {
                  "version": 1,
                  "scope": "loopbackOnly",
                  "secret-canary": true,
                  "checkpoint": null
                }
                """);

            OperationResult<BreakpointPlan> result = BreakpointPlanFileReader.Read(path, CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            OperationDiagnostic diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(CompileBreakpointPlanOperation.InvalidCode, diagnostic.Code);
            Assert.DoesNotContain("secret-canary", diagnostic.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void BreakpointPlanFileRejectsDuplicateMembers()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "breakpoints.json");
            File.WriteAllText(
                path,
                """
                {
                  "version": 1,
                  "scope": "loopbackOnly",
                  "scope": "anyHttpOrigin",
                  "checkpoint": {
                    "matcher": {
                      "pattern": "http://127.0.0.1/items",
                      "method": "GET",
                      "mode": "exact",
                      "comparison": "native"
                    },
                    "stages": "request"
                  }
                }
                """);

            OperationResult<BreakpointPlan> result = BreakpointPlanFileReader.Read(path, CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(CompileBreakpointPlanOperation.InvalidCode, Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public async Task OversizedBreakpointPlanIsUnreadableBeforeListening()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "breakpoints.json");
            File.WriteAllBytes(path, PaddedBreakpointPlan(OversizedBreakpointPlanBytes));
            int port = AvailablePort();

            CliReport report = await RunBreakpointPlanRefusalAsync(directory, path, port);

            Assert.Equal(CliExitCodes.InvalidInput, report.ExitCode);
            Assert.Equal(BreakpointPlanFileReader.UnreadableCode, Assert.Single(report.Errors).Code);
            AssertListenerReleased(port);
        }

        [Fact]
        public async Task MalformedBreakpointPlanIsInvalidBeforeListening()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "breakpoints.json");
            File.WriteAllText(path, "{");
            int port = AvailablePort();

            CliReport report = await RunBreakpointPlanRefusalAsync(directory, path, port);

            Assert.Equal(CliExitCodes.InvalidInput, report.ExitCode);
            Assert.Equal(CompileBreakpointPlanOperation.InvalidCode, Assert.Single(report.Errors).Code);
            AssertListenerReleased(port);
        }

        [Fact]
        public async Task BreakpointPlanDirectoryIsUnreadableBeforeListening()
        {
            using var directory = new CliTestDirectory();
            int port = AvailablePort();

            CliReport report = await RunBreakpointPlanRefusalAsync(directory, directory.Root, port);

            Assert.Equal(CliExitCodes.InvalidInput, report.ExitCode);
            Assert.Equal(BreakpointPlanFileReader.UnreadableCode, Assert.Single(report.Errors).Code);
            AssertListenerReleased(port);
        }

        [Fact]
        public async Task GatewayRefusesLoopbackOnlyBreakpointPlanBeforeListening()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "breakpoints.json");
            File.WriteAllText(
                path,
                """
                {
                  "version": 1,
                  "scope": "loopbackOnly",
                  "checkpoint": {
                    "matcher": {
                      "pattern": "http://127.0.0.1/items",
                      "method": "GET",
                      "mode": "exact",
                      "comparison": "native"
                    },
                    "stages": "request"
                  }
                }
                """);
            int port = AvailablePort();

            CliReport report = await RunBreakpointPlanRefusalAsync(directory, path, port, "http://gateway.test:8080");

            Assert.Equal(CliExitCodes.InvalidInput, report.ExitCode);
            Assert.Equal(CompileBreakpointPlanOperation.InvalidCode, Assert.Single(report.Errors).Code);
            AssertListenerReleased(port);
        }

        [Theory]
        [InlineData("capture --duration-seconds 10 --out capture.xmatcap", "cli.usage.missing-option", "--port")]
        [InlineData("capture --port 8888 --out capture.xmatcap", "cli.usage.missing-option", "--duration-seconds")]
        [InlineData("capture --port 8888 --duration-seconds 10", "cli.usage.missing-option", "--out")]
        [InlineData("capture --port 8888 --duration-seconds 10 --out secret-canary.saz", "cli.usage.invalid-value", "--out")]
        [InlineData("capture --port 0 --duration-seconds 10 --out capture.xmatcap", "cli.usage.invalid-value", "--port")]
        [InlineData("capture --port 8888 --duration-seconds 86401 --out capture.xmatcap", "cli.usage.invalid-value", "--duration-seconds")]
        [InlineData("capture secret-canary --port 8888 --duration-seconds 10 --out capture.xmatcap", "cli.usage.unexpected-argument", "INPUT")]
        public void CaptureUsageErrorsNameTheOption(string commandLine, string code, string option)
        {
            CliParseResult result = CliCommandLine.Parse(commandLine.Split(' '));
            Assert.False(result.Succeeded);
            Assert.Equal(code, result.Error.Code);
            Assert.Contains(option, result.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-canary", result.Error.Message);
        }

        [Fact]
        public async Task OccupiedListeningPortIsAConflictAndPublishesNothing()
        {
            using var directory = new CliTestDirectory();
            using var occupied = new TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "capture", "--port", port.ToString(), "--duration-seconds", "1", "--out", "capture.xmatcap");
            CliAssert.ExitCode(5, run);
            Assert.Equal(new[] { "capture.listen.unavailable" }, run.ErrorCodes());
            Assert.DoesNotContain(directory.Name, run.Stdout + run.Stderr);
            Assert.Empty(directory.Entries());
        }

        [Fact]
        public async Task ForegroundCaptureRoutesThroughUpstreamWithoutDirectFallbackAndRecordsProvenance()
        {
            using var directory = new CliTestDirectory();
            await using var gateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(new(Status: 201, Reason: "Gateway", Body: "gateway-response"u8.ToArray())));
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory,
                directory.Root,
                "capture",
                "--port", port.ToString(),
                "--duration-seconds", "2",
                "--out", "capture.xmatcap",
                "--upstream-proxy", gateway.Url);
            await child.WaitForCaptureReadinessAsync();

            using HttpClient client = Client(port);
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://origin.invalid/gateway");
            request.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic eA==");
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("gateway-response", await response.Content.ReadAsStringAsync());

            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(0, run);
            JsonElement gatewayReport = run.Json().GetProperty("capture").GetProperty("gateway");
            Assert.Equal("Upstream", gatewayReport.GetProperty("kind").GetString());
            Assert.Equal(gateway.Url, gatewayReport.GetProperty("endpoint").GetString());
            Assert.False(gatewayReport.TryGetProperty("password", out _));
            LoopbackRequest observed = Assert.Single(gateway.Requests);
            Assert.Equal("http://origin.invalid/gateway", observed.Target);
            Assert.Null(observed.Header("Proxy-Authorization"));
            using var capture = new SqLtReadonlyDatabase(Path.Join(directory.Root, "capture.xmatcap"));
            IDataRecord row = Assert.Single(capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal("upstream", row.Str(WebProxyCaptureSchema.Egress));
            Assert.DoesNotContain("origin.invalid", run.Stdout + run.Stderr);
        }

        [Fact]
        public async Task AutoResponderAnswerInGatewayModeContactsNeitherGatewayNorOrigin()
        {
            using var directory = new CliTestDirectory();
            const string Url = "http://origin.invalid/local-answer";
            var rules = new AutoResponderRules();
            rules.Add(new AutoResponderRule(Url, "GET", 203, "", "local", 0));
            File.WriteAllText(Path.Join(directory.Root, "rules.json"), rules.Export(), new UTF8Encoding(false));
            await using var gateway = new LoopbackProxy(_ => new ProxyAnswer.Respond(LoopbackResponse.Ok("wrong")));
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory,
                directory.Root,
                "capture",
                "--port", port.ToString(),
                "--duration-seconds", "2",
                "--out", "capture.xmatcap",
                "--autoresponder", "rules.json",
                "--upstream-proxy", gateway.Url);
            await child.WaitForCaptureReadinessAsync();

            using HttpClient client = Client(port);
            using HttpResponseMessage response = await client.GetAsync(Url);
            Assert.Equal((HttpStatusCode)203, response.StatusCode);
            Assert.Equal("local", await response.Content.ReadAsStringAsync());
            XmatRun run = await child.CompleteAsync();

            CliAssert.ExitCode(0, run);
            Assert.Empty(gateway.Requests);
            using var capture = new SqLtReadonlyDatabase(Path.Join(directory.Root, "capture.xmatcap"));
            IDataRecord row = Assert.Single(capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal("not-forwarded", row.Str(WebProxyCaptureSchema.Egress));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not a certificate")]
        public async Task UnusableRootAuthorityIsInvalidInputBeforeListening(string contents)
        {
            using var directory = new CliTestDirectory();
            if (contents != null)
            {
                File.WriteAllText(Path.Join(directory.Root, "root.pfx"), contents);
            }
            int port = AvailablePort();
            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "capture", "--port", port.ToString(), "--duration-seconds", "1",
                "--out", "capture.xmatcap", "--root-pfx", "root.pfx");
            CliAssert.ExitCode(3, run);
            Assert.Equal(new[] { "capture.ca.invalid" }, run.ErrorCodes());
            Assert.DoesNotContain(directory.Name, run.Stdout + run.Stderr);
            Assert.DoesNotContain("capture.xmatcap", directory.Entries());
            AssertListenerReleased(port);
        }

        [Theory]
        [InlineData("missing\\capture.xmatcap", 2, "cli.output.parent-missing")]
        [InlineData("existing.xmatcap", 5, "cli.output.exists")]
        public async Task OutputMistakesFailBeforeListening(string output, int exitCode, string code)
        {
            using var directory = new CliTestDirectory();
            File.WriteAllText(Path.Join(directory.Root, "existing.xmatcap"), "keep");
            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "capture", "--port", AvailablePort().ToString(), "--duration-seconds", "1", "--out", output);
            CliAssert.ExitCode(exitCode, run);
            Assert.Equal(new[] { code }, run.ErrorCodes());
            Assert.Equal(new[] { "existing.xmatcap" }, directory.Entries());
            Assert.Equal("keep", File.ReadAllText(Path.Join(directory.Root, "existing.xmatcap")));
        }

        [Theory]
        [InlineData(null, "capture.profile.unreadable")]
        [InlineData("{\"version\":1,\"initial\":{\"mode\":\"off\"},\"secret-canary\":1}", "capture.profile.invalid")]
        [InlineData("{\"version\":2,\"initial\":{\"mode\":\"off\"}}", "capture.profile.invalid")]
        [InlineData("{\"version\":1,\"initial\":{\"mode\":\"off\"},\"schedule\":[{\"afterSeconds\":2,\"profile\":{\"mode\":\"broken\"}}]}",
            "capture.profile.invalid")]
        public async Task UnusableShapingProfileIsInvalidInputBeforeListening(string profile, string code)
        {
            using var directory = new CliTestDirectory();
            if (profile != null)
            {
                File.WriteAllText(Path.Join(directory.Root, "profile.json"), profile);
            }
            int port = AvailablePort();
            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "capture", "--port", port.ToString(), "--duration-seconds", "2",
                "--out", "capture.xmatcap", "--shape-profile", "profile.json");
            CliAssert.ExitCode(3, run);
            Assert.Equal(new[] { code }, run.ErrorCodes());
            Assert.DoesNotContain("secret-canary", run.Stdout + run.Stderr);
            Assert.DoesNotContain(directory.Name, run.Stdout + run.Stderr);
            Assert.DoesNotContain("capture.xmatcap", directory.Entries());
            AssertListenerReleased(port);
        }

        [Theory]
        [InlineData(null, "autoresponder.rules.unreadable")]
        [InlineData("{\"secret-canary\":\"invalid\"}", "autoresponder.rules.invalid")]
        public async Task UnusableAutoResponderFileFailsBeforeListening(string contents, string code)
        {
            using var directory = new CliTestDirectory();
            if (contents != null)
            {
                File.WriteAllText(Path.Join(directory.Root, "rules.json"), contents);
            }
            int port = AvailablePort();
            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "capture", "--port", port.ToString(), "--duration-seconds", "1",
                "--out", "capture.xmatcap", "--autoresponder", "rules.json");

            CliAssert.ExitCode(3, run);
            Assert.Equal(new[] { code }, run.ErrorCodes());
            Assert.DoesNotContain("secret-canary", run.Stdout + run.Stderr);
            Assert.DoesNotContain(directory.Name, run.Stdout + run.Stderr);
            Assert.DoesNotContain("capture.xmatcap", directory.Entries());
            AssertListenerReleased(port);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AutoResponderRulesMockCaptureRequestsWithoutContactingAnOrigin(bool useTls)
        {
            using var directory = new CliTestDirectory();
            string scheme = useTls ? "https" : "http";
            string url = $"{scheme}://synthetic.invalid/mock";
            const string responseBody = "synthetic mock response";
            var rules = new AutoResponderRules();
            AutoResponderRule rule = new(url, "GET", 503, "", responseBody, 0);
            rules.Add(rule);
            File.WriteAllText(Path.Join(directory.Root, "rules.json"), rules.Export(), new UTF8Encoding(false));
            int port = AvailablePort();
            var args = new List<string>
            {
                "capture", "--port", port.ToString(), "--duration-seconds", "2",
                "--out", "capture.xmatcap",
            };
            if (useTls)
            {
                using RSA rsa = RSA.Create(2048);
                var request = new CertificateRequest(
                    "CN=XMAT synthetic CA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
                using X509Certificate2 root = request.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
                File.WriteAllBytes(Path.Join(directory.Root, "root.pfx"), root.Export(X509ContentType.Pfx));
                args.Add("--root-pfx");
                args.Add("root.pfx");
            }
            args.Add("--autoresponder");
            args.Add("rules.json");

            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, args.ToArray());
            await child.WaitForCaptureReadinessAsync();

            using var client = Client(port);
            using var message = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = useTls ? HttpVersion.Version20 : HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(responseBody, await response.Content.ReadAsStringAsync());
            Assert.Equal(message.Version, response.Version);

            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(0, run);
            using var capture = new SqLtReadonlyDatabase(Path.Join(directory.Root, "capture.xmatcap"));
            IDataRecord record = Assert.Single(
                capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords,
                item => item.Str(WebServiceCaptureMethod.FieldKey_RequestMethod) == "GET");
            Assert.Equal("synthetic.invalid", record.Str(WebServiceCaptureMethod.FieldKey_RequestHost));
            Assert.Equal(useTls ? "/mock" : url, record.Str(WebServiceCaptureMethod.FieldKey_RequestPath));
            Assert.Equal("503", record.Str(WebServiceCaptureMethod.FieldKey_RequestStatus));
            Assert.Equal(responseBody,
                Encoding.UTF8.GetString(Convert.FromBase64String(record.Str(WebServiceCaptureMethod.FieldKey_ResponseBody))));
            Assert.Equal(ResponseIntervention.ForAutoResponder(rule.Id),
                WebProxyCaptureSchema.ReadResponseIntervention(record));
            Assert.Equal(
                useTls
                    ? new[] { "capture.xmatcap", "root.pfx", "rules.json" }
                    : new[] { "capture.xmatcap", "rules.json" },
                directory.Entries());
        }

        [Fact]
        public async Task CancellationWhileReadingTheShapingProfileIsCancelledNotInternal()
        {
            using var directory = new CliTestDirectory();
            string profile = Path.Join(directory.Root, "profile.json");
            File.WriteAllText(profile, "{\"version\":1,\"initial\":{\"mode\":\"off\"}}");
            CliParseResult parsed = CliCommandLine.Parse(new[]
            {
                "capture", "--port", AvailablePort().ToString(), "--duration-seconds", "1",
                "--out", Path.Join(directory.Root, "capture.xmatcap"), "--shape-profile", profile,
            });
            using var stdout = new MemoryStream();
            using var stderr = new StringWriter();

            CliReport report = await CliCaptureCommand.RunAsync(
                parsed.Request, "cancelled", new CliConsole(stdout, stderr), new CancellationToken(true));

            Assert.Equal(CliExitCodes.Cancelled, report.ExitCode);
            Assert.Equal(new[] { "cli.cancelled" }, report.Errors.Select(error => error.Code));
            Assert.Equal(new[] { "profile.json" }, directory.Entries());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task SuppliedAuthorityCapturesHttpsBodiesWithoutGuiStorage(int httpVersion)
        {
            using var directory = new CliTestDirectory();
            GuiStorageProbe gui = GuiStorageProbe.Capture();
            using RSA rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=XMAT synthetic CA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using X509Certificate2 root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(Path.Join(directory.Root, "root.pfx"), root.Export(X509ContentType.Pfx));
            byte[] body = new byte[32 * 1024];
            Array.Fill(body, (byte)42);
            await using var origin = await LoopbackOrigin.StartAsync(
                context => context.Response.Body.WriteAsync(body).AsTask(), useTls: true, useHttp3: httpVersion == 3);
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", "capture.xmatcap",
                "--root-pfx", "root.pfx", "--down-kbps", "1000");
            await child.WaitForCaptureReadinessAsync();
            using var client = httpVersion == 3 ? new HttpClient(new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            }) : Client(port);
            client.Timeout = TrafficRequestTimeout;
            using var message = new HttpRequestMessage(HttpMethod.Post,
                httpVersion == 3 ? $"https://127.0.0.1:{port}/secure" : origin.Url("/secure"))
            {
                Version = httpVersion == 3 ? HttpVersion.Version30 : httpVersion == 2 ? HttpVersion.Version20 : HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(body),
            };
            if (httpVersion == 3)
                message.Headers.Host = $"localhost:{origin.Port}";
            using HttpResponseMessage response = await client.SendAsync(message);
            Assert.Equal(message.Version, response.Version);
            Assert.Equal(body, await response.Content.ReadAsByteArrayAsync());
            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(0, run);
            using var capture = new SqLtReadonlyDatabase(Path.Join(directory.Root, "capture.xmatcap"));
            var row = Assert.Single(capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords,
                row => row.Str(WebServiceCaptureMethod.FieldKey_RequestMethod) == "POST");
            Assert.Equal(body, Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_RequestBody)));
            Assert.Equal(body, Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody)));
            if (httpVersion == 3)
            {
                Assert.StartsWith("POST /secure HTTP/3", row.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders));
                Assert.StartsWith("HTTP/3 200", row.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders));
            }
            Assert.Equal(new[] { "capture.xmatcap", "root.pfx" }, directory.Entries());
            gui.AssertUnchanged();
        }

        [Fact]
        public async Task LongStagingPathCapturesBodiesAndPublishesWithoutSidecars()
        {
            using var directory = new CliTestDirectory();
            // A normal-length output can require a staging path beyond Windows' classic limit.
            int padding = Math.Max(1, 240 - Path.Join(directory.Root, "capture.xmatcap").Length - 1);
            string folder = Path.Join(directory.Root, new string('p', padding));
            Directory.CreateDirectory(folder);
            string output = Path.Join(folder, "capture.xmatcap");
            byte[] body = Encoding.UTF8.GetBytes("synthetic capture body");
            await using var origin = await LoopbackOrigin.StartAsync(
                context => context.Response.Body.WriteAsync(body).AsTask());
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", output);
            await child.WaitForCaptureReadinessAsync();
            using var client = Client(port);
            using var content = new ByteArrayContent(body);
            using HttpResponseMessage response = await client.PostAsync(origin.Url("/upload"), content);
            Assert.Equal(body, await response.Content.ReadAsByteArrayAsync());
            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(0, run);
            Assert.Equal(new[] { output }, Directory.GetFileSystemEntries(folder));
            using var capture = new SqLtReadonlyDatabase(output);
            var row = Assert.Single(capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal(body, Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_RequestBody)));
            Assert.Equal(body, Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody)));
            AssertListenerReleased(port);
        }

        [Fact]
        public async Task CapturedServiceCallsAreAnalyzed()
        {
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync();
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", "capture.xmatcap");
            await child.WaitForCaptureReadinessAsync();
            using var client = Client(port);
            using var request = new HttpRequestMessage(HttpMethod.Get, origin.Url("/users"));
            // The rules analyze Xbox services calls only; this header marks the request as one.
            request.Headers.Add("x-xbl-api-build-version", "adk");
            using HttpResponseMessage response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            CliAssert.ExitCode(0, await child.CompleteAsync());

            XmatRun analysis = await XmatProcess.RunAsync(
                directory.Root, "analyze", "capture.xmatcap", "--out", "analysis");

            CliAssert.ExitCode(0, analysis);
            Assert.Equal(1, analysis.Json().GetProperty("totals").GetProperty("calls").GetInt32());
        }

        [Fact]
        public async Task CapturedRequestsCanBeReplayedAndSanitizedWithoutLegacyConsent()
        {
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync();
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", "capture.xmatcap");
            await child.WaitForCaptureReadinessAsync();
            using var client = Client(port);
            using var request = new HttpRequestMessage(HttpMethod.Get, origin.Url("/quoted"));
            const string quoted = "\"double\" 'single'";
            request.Headers.Add("X-Quoted", quoted);
            using HttpResponseMessage response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            CliAssert.ExitCode(0, await child.CompleteAsync());

            XmatRun replay = await XmatProcess.RunAsync(
                directory.Root, "replay", "capture.xmatcap", "--request", "1", "--out", "replayed");
            CliAssert.ExitCode(0, replay);
            Assert.Equal(2, origin.Requests.Count);
            Assert.All(origin.Requests, observed => Assert.Equal(quoted, observed.Headers["X-Quoted"]));

            XmatRun export = await XmatProcess.RunAsync(
                directory.Root, "export", "capture.xmatcap", "--format", "sanitized-saz", "--out", "sanitized.saz");
            CliAssert.ExitCode(0, export);
            Assert.True(File.Exists(Path.Join(directory.Root, "sanitized.saz")));
            Assert.DoesNotContain(export.Json().GetProperty("warnings").EnumerateArray(),
                warning => warning.GetProperty("code").GetString() == "export.sanitization.header-provenance-unknown");
        }

        [Fact]
        public async Task EmptyBlockedCaptureStillKeepsHistoryForHeadlessAnalysis()
        {
            using var directory = new CliTestDirectory();
            XmatRun capture = await XmatProcess.RunAsync(
                directory.Root, "capture", "--port", AvailablePort().ToString(),
                "--duration-seconds", "1", "--out", "blocked.xmatcap", "--shape", "broken");
            CliAssert.ExitCode(0, capture);
            Assert.Equal(0, capture.Json().GetProperty("capture").GetProperty("records").GetInt64());
            XmatRun analysis = await XmatProcess.RunAsync(
                directory.Root, "analyze", "blocked.xmatcap", "--out", "analysis");
            Assert.True(analysis.Json().TryGetProperty("networkShaping", out _), analysis.Stdout);
            Assert.Equal(new[] { "blocked.xmatcap" }, directory.Entries());
        }

        [Fact]
        public async Task ExplicitBodyDeadlineReachesTheProductionReader()
        {
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync();
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", "capture.xmatcap",
                "--body-timeout-seconds", "1");
            await child.WaitForCaptureReadinessAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"POST {origin.Url("/slow")} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n" +
                "Content-Length: 2\r\nConnection: close\r\n\r\na"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            Assert.StartsWith("HTTP/1.1 408", await reader.ReadLineAsync(timeout.Token));
            Assert.Empty(origin.Requests);
            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(0, run);
            using var capture = new SqLtReadonlyDatabase(Path.Join(directory.Root, "capture.xmatcap"));
            NetworkShapingMetadata history = NetworkShapingMetadata.Parse(
                Assert.Single(capture.TableByName("CaptureDevices").Dataset.DataRecords).Str(NetworkShapingMetadata.DeviceField));
            Assert.Equal(1, Assert.Single(history.Traces).BodyTimeoutSeconds);
        }

        [Fact]
        public async Task ForegroundCaptureSavesBytesAndScheduledShapingHistory()
        {
            using var directory = new CliTestDirectory();
            GuiStorageProbe gui = GuiStorageProbe.Capture();
            byte[] body = Enumerable.Range(0, 128 * 1024).Select(index => (byte)(index % 251)).ToArray();
            byte[] unshapedBody = Enumerable.Range(0, 2 * 1024 * 1024).Select(index => (byte)(index % 251)).ToArray();
            await using var origin = await LoopbackOrigin.StartAsync(
                context => context.Response.Body.WriteAsync(
                    context.Request.Path == "/after" ? unshapedBody : body).AsTask());
            File.WriteAllText(Path.Join(directory.Root, "profile.json"), """
                {"version":1,"initial":{"mode":"shape","downKbps":64},
                 "schedule":[{"afterSeconds":2,"profile":{"mode":"off"}}],"bodyTimeoutSeconds":1800}
                """);
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", "capture.xmatcap",
                "--shape-profile", "profile.json");
            await child.WaitForCaptureReadinessAsync();
            using var client = Client(port);
            using var content = new ByteArrayContent(body);
            // At 64 kbps this response needs over 16 seconds unless the scheduled Off releases it.
            // Completing inside the client's ten-second timeout checks that behavior without a throughput benchmark.
            client.Timeout = TimeSpan.FromSeconds(10);
            using HttpResponseMessage response = await client.PostAsync(origin.Url("/upload"), content);
            Assert.Equal(body, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(unshapedBody, await client.GetByteArrayAsync(origin.Url("/after")));
            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(0, run);
            Assert.False(run.WindowSeen);
            Assert.Equal(2, run.Json().GetProperty("capture").GetProperty("records").GetInt64());
            Assert.DoesNotContain(directory.Name, run.Stdout + run.Stderr);
            Assert.Equal(new[] { "capture.xmatcap", "profile.json" }, directory.Entries());
            Assert.Equal(body, origin.Requests.First().Body);
            using var capture = new SqLtReadonlyDatabase(Path.Join(directory.Root, "capture.xmatcap"));
            var rows = capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords.ToArray();
            Assert.Equal(2, rows.Length);
            Assert.Equal(body, Convert.FromBase64String(rows[0].Str(WebServiceCaptureMethod.FieldKey_RequestBody)));
            Assert.Equal(body, Convert.FromBase64String(rows[0].Str(WebServiceCaptureMethod.FieldKey_ResponseBody)));
            Assert.Equal(unshapedBody, Convert.FromBase64String(rows[1].Str(WebServiceCaptureMethod.FieldKey_ResponseBody)));
            NetworkShapingMetadata history = NetworkShapingMetadata.Parse(
                Assert.Single(capture.TableByName("CaptureDevices").Dataset.DataRecords).Str(NetworkShapingMetadata.DeviceField));
            NetworkShapingTrace trace = Assert.Single(history.Traces);
            Assert.Equal(1800, trace.BodyTimeoutSeconds);
            Assert.Collection(trace.Changes,
                change => Assert.Equal(new NetworkShapingProfile(NetworkShapingMode.Shape, DownKbps: 64), change.Profile),
                change => Assert.Equal(NetworkShapingProfile.Off, change.Profile));
            Assert.True(trace.Changes[1].Timestamp - trace.Changes[0].Timestamp >= TimeSpan.FromSeconds(2),
                "The scheduled profile change must not be applied before its requested delay.");
            AssertListenerReleased(port);
            gui.AssertUnchanged();
        }

        [Fact]
        public async Task CancelledForegroundCaptureReleasesListenerAndPublishesNothing()
        {
            using var directory = new CliTestDirectory();
            using var helper = new CliTestDirectory();
            using ConsoleSignal signal = await ConsoleSignal.StartAsync(helper.Root);
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", "capture.xmatcap");
            await child.WaitForCaptureReadinessAsync();
            await signal.SendAsync(child.Id, ConsoleSignal.CtrlBreak);
            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(130, run);
            Assert.Empty(directory.Entries());
            Assert.Equal("completed", run.Json().GetProperty("cleanup").GetProperty("state").GetString());
            AssertListenerReleased(port);
        }

        [Fact]
        public async Task OpaqueTlsStillForwardsWithoutAUserCertificate()
        {
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync(useTls: true);
            int port = AvailablePort();
            using XmatChild child = XmatProcess.Start(
                XmatProcess.CliDirectory, directory.Root, "capture",
                "--port", port.ToString(), "--duration-seconds", TrafficCaptureDurationSeconds, "--out", "capture.xmatcap");
            await child.WaitForCaptureReadinessAsync();
            using var client = Client(port);
            Assert.Equal("origin-ok", await client.GetStringAsync(origin.Url("/opaque")));
            XmatRun run = await child.CompleteAsync();
            CliAssert.ExitCode(0, run);
            Assert.Contains(run.Json().GetProperty("warnings").EnumerateArray(),
                warning => warning.GetProperty("code").GetString() == "capture.tls.opaque");
            using var capture = new SqLtReadonlyDatabase(Path.Join(directory.Root, "capture.xmatcap"));
            var row = Assert.Single(capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal("CONNECT", row.Str(WebServiceCaptureMethod.FieldKey_RequestMethod));
            Assert.Empty(row.Str(WebServiceCaptureMethod.FieldKey_RequestBody));
        }

        [Fact]
        public async Task ClearHttpInsideConnectRecordsBothRowsAsHttp()
        {
            using var directory = new CliTestDirectory();
            using RSA rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=XMAT synthetic CA",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(
                    true,
                    false,
                    0,
                    true));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign,
                    true));
            using X509Certificate2 root =
                request.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(
                Path.Join(
                    directory.Root,
                    "root.pfx"),
                root.Export(
                    X509ContentType.Pfx));
            await using var origin =
                await LoopbackOrigin.StartAsync();
            int port =
                AvailablePort();
            using XmatChild child =
                XmatProcess.Start(
                    XmatProcess.CliDirectory,
                    directory.Root,
                    "capture",
                    "--port",
                    port.ToString(),
                    "--duration-seconds",
                    TrafficCaptureDurationSeconds,
                    "--out",
                    "capture.xmatcap",
                    "--root-pfx",
                    "root.pfx");
            await child.WaitForCaptureReadinessAsync();
            using var timeout =
                new CancellationTokenSource(
                    TrafficRequestTimeout);
            using var client =
                new TcpClient();
            await client.ConnectAsync(
                IPAddress.Loopback,
                port,
                timeout.Token);
            using NetworkStream stream =
                client.GetStream();
            using var reader =
                new StreamReader(
                    stream,
                    Encoding.ASCII,
                    leaveOpen: true);
            string authority =
                $"127.0.0.1:{origin.Port}";

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"CONNECT {authority} HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n\r\n"),
                timeout.Token);
            await stream.FlushAsync(
                timeout.Token);
            Assert.StartsWith(
                "HTTP/1.1 200",
                await reader.ReadLineAsync(
                    timeout.Token),
                StringComparison.Ordinal);
            string header;
            do
            {
                header =
                    await reader.ReadLineAsync(
                        timeout.Token);
            }
            while (!string.IsNullOrEmpty(header));

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    "GET /cli-clear HTTP/1.1\r\n" +
                    $"Host: {authority}\r\n" +
                    "Connection: close\r\n\r\n"),
                timeout.Token);
            await stream.FlushAsync(
                timeout.Token);
            string response =
                await reader.ReadToEndAsync(
                    timeout.Token);
            Assert.Contains(
                "origin-ok",
                response,
                StringComparison.Ordinal);

            XmatRun run =
                await child.CompleteAsync();
            CliAssert.ExitCode(
                0,
                run);
            using var capture =
                new SqLtReadonlyDatabase(
                    Path.Join(
                        directory.Root,
                        "capture.xmatcap"));
            IDataRecord[] rows =
                capture.TableByName(
                    WebServiceCaptureMethod.TableName)
                    .Dataset.DataRecords
                    .OrderBy(row => row.RowId)
                    .ToArray();
            Assert.Collection(
                rows,
                connect =>
                {
                    Assert.Equal(
                        "CONNECT",
                        connect.Str(
                            WebServiceCaptureMethod
                                .FieldKey_RequestMethod));
                    Assert.Equal(
                        Uri.UriSchemeHttp,
                        connect.Str(
                            WebServiceCaptureMethod
                                .FieldKey_RequestScheme));
                },
                inner =>
                {
                    Assert.Equal(
                        "GET",
                        inner.Str(
                            WebServiceCaptureMethod
                                .FieldKey_RequestMethod));
                    Assert.Equal(
                        Uri.UriSchemeHttp,
                        inner.Str(
                            WebServiceCaptureMethod
                                .FieldKey_RequestScheme));
                    Assert.Equal(
                        "/cli-clear",
                        inner.Str(
                            WebServiceCaptureMethod
                                .FieldKey_RequestPath));
                });
        }

        private static HttpClient Client(int port) => new(new HttpClientHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        })
        { Timeout = TrafficRequestTimeout };

        private static int AvailablePort() => ProxyTestHarness.GetAvailableProxyPort();

        [Fact]
        public async Task HeadlessEditTargetLivesOnlyDuringItsSingleArmedRun()
        {
            using var directory = new CliTestDirectory();
            int port = AvailablePort();
            CaptureProxyRequest request = CaptureRequest(directory, port, durationSeconds: 60);
            await using var queue = new BreakpointCoordinator("http://127.0.0.1/identity");
            await using var run = new BreakpointOperator(queue, Guid.NewGuid());
            var operation = new CaptureProxyOperation(queue, run);
            using var cancellation = new CancellationTokenSource();
            var ready = new CaptureReadyProgress();

            Assert.Null(operation.EditTarget);
            Task<OperationResult<CaptureProxyResult>> active = operation.ExecuteAsync(
                request,
                new OperationContext(progress: ready),
                cancellation.Token);
            await ready.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
            BreakpointEditTarget target = Assert.IsType<BreakpointEditTarget>(operation.EditTarget);

            OperationResult<CaptureProxyResult> second = await operation.ExecuteAsync(
                request,
                OperationContext.None,
                CancellationToken.None);

            Assert.Equal(OperationOutcome.Conflict, second.Outcome);
            Assert.Same(target, operation.EditTarget);
            cancellation.Cancel();
            Assert.Equal(
                OperationOutcome.Cancelled,
                (await active.WaitAsync(TimeSpan.FromSeconds(20))).Outcome);
            Assert.Null(operation.EditTarget);
            var staleIdentity = new BreakpointPauseIdentity(
                target.CaptureId,
                target.CaptureEpoch,
                run.RunId,
                run.Generation,
                Guid.NewGuid(),
                1);
            OperationResult<BreakpointEditDecisionResult> stale =
                await new BreakpointEditDecisionOperation().ExecuteAsync(
                    new(
                        target,
                        staleIdentity,
                        new BreakpointPatch(Request: new(Method: "GET")),
                        BreakpointEditConsent.None,
                        BreakpointEditActor.Cli),
                    OperationContext.None,
                    CancellationToken.None);
            Assert.Equal(OperationOutcome.PrerequisiteMissing, stale.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.RunEnded, stale.Value.Status);
        }

        [Fact]
        public async Task HeadlessEditTargetRetiresWhenItsDurationEnds()
        {
            using var directory = new CliTestDirectory();
            await using var queue = new BreakpointCoordinator("http://127.0.0.1/duration");
            await using var run = new BreakpointOperator(queue, Guid.NewGuid());
            var operation = new CaptureProxyOperation(queue, run);
            BreakpointEditTarget target = null;
            var ready = new CaptureReadyProgress(() => target = operation.EditTarget);

            Task<OperationResult<CaptureProxyResult>> running = operation.ExecuteAsync(
                CaptureRequest(directory, AvailablePort(), durationSeconds: 1),
                new OperationContext(progress: ready),
                CancellationToken.None);
            await ready.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(target);

            Assert.True((await running.WaitAsync(TimeSpan.FromSeconds(20))).Succeeded);
            Assert.Null(operation.EditTarget);
            var identity = new BreakpointPauseIdentity(
                target.CaptureId,
                target.CaptureEpoch,
                run.RunId,
                run.Generation,
                Guid.NewGuid(),
                1);
            OperationResult<BreakpointEditDecisionResult> stale =
                await new BreakpointEditDecisionOperation().ExecuteAsync(
                    new(
                        target,
                        identity,
                        new BreakpointPatch(Request: new(Method: "GET")),
                        BreakpointEditConsent.None,
                        BreakpointEditActor.Cli),
                    OperationContext.None,
                    CancellationToken.None);
            Assert.Equal(OperationOutcome.PrerequisiteMissing, stale.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.RunEnded, stale.Value.Status);
        }

        [Fact]
        public async Task FreshHeadlessCaptureOperationsPublishFreshIdentities()
        {
            using var directory = new CliTestDirectory();

            Guid first = await RunIdentityAsync(directory, AvailablePort());
            Guid second = await RunIdentityAsync(directory, AvailablePort());

            Assert.NotEqual(first, second);
        }

        [Fact]
        public async Task FailedAndUnarmedHeadlessStartsPublishNoEditTarget()
        {
            using var directory = new CliTestDirectory();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int occupied = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                await using var queue = new BreakpointCoordinator("http://127.0.0.1/failure");
                await using var run = new BreakpointOperator(queue, Guid.NewGuid());
                var failed = new CaptureProxyOperation(queue, run);

                OperationResult<CaptureProxyResult> result = await failed.ExecuteAsync(
                    CaptureRequest(directory, occupied, durationSeconds: 1),
                    OperationContext.None,
                    CancellationToken.None);

                Assert.False(result.Succeeded);
                Assert.Null(failed.EditTarget);
            }
            finally
            {
                listener.Stop();
            }

            int unarmedPort = AvailablePort();
            var unarmed = new CaptureProxyOperation();
            using var cancellation = new CancellationTokenSource();
            var ready = new CaptureReadyProgress();
            Task<OperationResult<CaptureProxyResult>> running = unarmed.ExecuteAsync(
                CaptureRequest(directory, unarmedPort, durationSeconds: 60),
                new OperationContext(progress: ready),
                cancellation.Token);
            await ready.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Null(unarmed.EditTarget);
            cancellation.Cancel();
            _ = await running.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Null(unarmed.EditTarget);
        }

        private static async Task<Guid> RunIdentityAsync(
            CliTestDirectory directory,
            int port)
        {
            await using var queue = new BreakpointCoordinator("http://127.0.0.1/fresh");
            await using var run = new BreakpointOperator(queue, Guid.NewGuid());
            var operation = new CaptureProxyOperation(queue, run);
            using var cancellation = new CancellationTokenSource();
            var ready = new CaptureReadyProgress();
            Task<OperationResult<CaptureProxyResult>> running = operation.ExecuteAsync(
                CaptureRequest(directory, port, durationSeconds: 60),
                new OperationContext(progress: ready),
                cancellation.Token);
            await ready.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Guid captureId = Assert.IsType<BreakpointEditTarget>(operation.EditTarget).CaptureId;
            cancellation.Cancel();
            _ = await running.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Null(operation.EditTarget);
            return captureId;
        }

        private static CaptureProxyRequest CaptureRequest(
            CliTestDirectory directory,
            int port,
            int durationSeconds)
        {
            string[] args =
            [
                "capture",
                "--port",
                port.ToString(),
                "--duration-seconds",
                durationSeconds.ToString(),
                "--out",
                Path.Join(directory.Root, $"{Guid.NewGuid():N}.xmatcap"),
            ];
            CliParseResult parsed = CliCaptureCommand.Parse(args);
            Assert.True(parsed.Succeeded);
            return parsed.Request.Capture;
        }

        private sealed class CaptureReadyProgress(Action listening = null) : IProgress<OperationProgress>
        {
            internal TaskCompletionSource Ready { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Report(OperationProgress value)
            {
                if (value.Phase == "capture.listening")
                {
                    listening?.Invoke();
                    Ready.TrySetResult();
                }
            }
        }

        private static byte[] PaddedBreakpointPlan(int size)
        {
            byte[] json = Encoding.UTF8.GetBytes(
                """
                {
                  "version": 1,
                  "scope": "loopbackOnly",
                  "checkpoint": {
                    "matcher": {
                      "pattern": "http://127.0.0.1/items",
                      "method": "GET",
                      "mode": "exact",
                      "comparison": "native"
                    },
                    "stages": "request"
                  }
                }
                """);
            Assert.InRange(json.Length, 1, size);
            var padded = new byte[size];
            json.CopyTo(padded, 0);
            padded.AsSpan(json.Length).Fill((byte)' ');
            return padded;
        }

        private static async Task<CliReport> RunBreakpointPlanRefusalAsync(
            CliTestDirectory directory,
            string planPath,
            int port,
            string upstreamProxy = null)
        {
            var args = new List<string>
            {
                "capture",
                "--port",
                port.ToString(),
                "--duration-seconds",
                "1",
                "--out",
                Path.Join(directory.Root, "capture.xmatcap"),
                "--breakpoints",
                planPath,
            };
            if (upstreamProxy != null)
            {
                args.Add("--upstream-proxy");
                args.Add(upstreamProxy);
            }
            CliParseResult parsed = CliCommandLine.Parse(args);
            Assert.True(parsed.Succeeded);
            var commands = Channel.CreateUnbounded<string>();
            using var error = new StringWriter();
            var console = new CliConsole(Stream.Null, error, token => commands.Reader.ReadAsync(token));
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return await CliCaptureCommand.RunAsync(parsed.Request, "breakpoint-plan-refusal", console, limit.Token);
        }

        [Theory]
        [InlineData("--break-request")]
        [InlineData("--break-mock-response")]
        [InlineData("--break-origin-response")]
        [InlineData("--breakpoints")]
        public async Task RedirectedBreakpointCommandRefusesBeforeListening(string mode)
        {
            using var directory = new CliTestDirectory();
            int port = AvailablePort();
            string[] args = ["capture", "--port", port.ToString(), "--duration-seconds", "1", "--out", "capture.xmatcap",
                mode, "http://127.0.0.1/secret-canary"];
            if (mode == "--break-mock-response") args = [.. args, "--autoresponder", "rules.json"];
            XmatRun run = await XmatProcess.RunAsync(directory.Root, args);
            CliAssert.ExitCode(2, run);
            Assert.Equal(new[] { "capture.breakpoint.terminal-required" }, run.ErrorCodes());
            Assert.DoesNotContain("secret-canary", run.Stdout + run.Stderr);
            Assert.Empty(directory.Entries());
            AssertListenerReleased(port);
        }

        [Theory]
        [InlineData("resume-all", nameof(BreakpointWaitStatus.Resumed))]
        [InlineData("abort-all", nameof(BreakpointWaitStatus.Aborted))]
        public async Task TerminalBulkDecisionUsesOneSnapshotAndReportsOutcomes(string command, string expectedName)
        {
            BreakpointWaitStatus expected = Enum.Parse<BreakpointWaitStatus>(expectedName);
            var queue = new BreakpointCoordinator("http://127.0.0.1/bulk", capacity: 3);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var lifetime = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Task<BreakpointWaitStatus>[] waiting =
            [
                queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, new("http://127.0.0.1/bulk"), limit.Token),
                queue.PauseAsync(new ClientRequest { RequestNumber = 2 }, new("http://127.0.0.1/bulk"), limit.Token),
                queue.PauseAsync(new ClientRequest { RequestNumber = 3 }, new("http://127.0.0.1/bulk"), limit.Token),
            ];
            Guid[] pauseIds = target.Snapshot().Pending.Select(pause => pause.Id).ToArray();
            var commands = Channel.CreateUnbounded<string>();
            using var notices = new StringWriter();
            var console = new CliConsole(Stream.Null, notices, token => commands.Reader.ReadAsync(token));
            Task running = CliBreakpointOperator.RunAsync(target, console, lifetime);
            try
            {
                await commands.Writer.WriteAsync(command, limit.Token);
                BreakpointWaitStatus[] outcomes = await Task.WhenAll(waiting).WaitAsync(limit.Token);

                Assert.All(outcomes, outcome => Assert.Equal(expected, outcome));
                string text = notices.ToString();
                Assert.Contains("3 accepted; 0 skipped", text, StringComparison.Ordinal);
                Assert.All(pauseIds, id => Assert.Contains($"xmat: {id:N}: accepted.", text, StringComparison.Ordinal));
            }
            finally
            {
                await lifetime.CancelAsync();
                await queue.StopAcceptingAndDrainAsync();
                await running;
                await queue.DisposeAsync();
            }
        }

        [Fact]
        public async Task TerminalBulkDecisionReportsAnEndedRunWithoutCancellingCaptureLifetime()
        {
            var queue = new BreakpointCoordinator("http://127.0.0.1/bulk");
            var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var lifetime = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var commands = Channel.CreateUnbounded<string>();
            using var notices = new LineNotices();
            var console = new CliConsole(Stream.Null, notices, token => commands.Reader.ReadAsync(token));
            await target.DisposeAsync();
            Task running = CliBreakpointOperator.RunAsync(target, console, lifetime);
            try
            {
                await commands.Writer.WriteAsync("resume-all", limit.Token);
                string notice = await notices.Lines.Reader.ReadAsync(limit.Token);

                Assert.Equal("xmat: breakpoint run ended; no decisions were applied.", notice);
                Assert.False(lifetime.IsCancellationRequested);
            }
            finally
            {
                await lifetime.CancelAsync();
                await queue.StopAcceptingAndDrainAsync();
                await running;
                await queue.DisposeAsync();
            }
        }

        [Fact]
        public async Task TerminalMultiStagePlanLabelsEachPauseFromThePauseItself()
        {
            var spec = new BreakpointPlanSpec(
                1,
                BreakpointTargetScope.LoopbackOnly,
                new(
                    new("http://127.0.0.1/multi", "GET", HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native),
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse));
            OperationResult<BreakpointPlan> compiled = await new CompileBreakpointPlanOperation().ExecuteAsync(
                spec,
                OperationContext.None,
                CancellationToken.None);
            Assert.True(compiled.Succeeded);
            await using var queue = new BreakpointCoordinator(compiled.Value, capacity: 2);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var lifetime = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var targetUri = new Uri("http://127.0.0.1/multi");
            BreakpointFlight requestFlight = queue.BeginFlight("GET", targetUri);
            var requestOne = new ClientRequest { RequestNumber = 1, Method = "GET" };
            Task<BreakpointWaitStatus> requestWaiting = queue.PauseAsync(
                requestFlight,
                BreakpointStage.Request,
                requestOne,
                targetUri,
                limit.Token);
            BreakpointFlight responseFlight = queue.BeginFlight("GET", targetUri);
            var requestTwo = new ClientRequest { RequestNumber = 2, Method = "GET" };
            Task<BreakpointWaitStatus> requestTwoWaiting = queue.PauseAsync(
                responseFlight,
                BreakpointStage.Request,
                requestTwo,
                targetUri,
                limit.Token);
            BreakpointPause requestTwoPause = target.Snapshot().Pending.Single(pause => pause.RequestNumber == 2);
            Assert.Equal(
                BreakpointDecisionStatus.Accepted,
                target.TryDecide(target.Generation, requestTwoPause.Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Resumed, await requestTwoWaiting);
            Task<BreakpointWaitStatus> responseWaiting = queue.PauseAsync(
                responseFlight,
                BreakpointStage.OriginResponse,
                requestTwo,
                targetUri,
                limit.Token,
                new ServerResponse { Status = "200" },
                EgressProvenance.Direct);
            Task<BreakpointWaitStatus>[] waiting =
            [
                requestWaiting,
                responseWaiting,
            ];
            var commands = Channel.CreateUnbounded<string>();
            using var notices = new LineNotices();
            var summary = new CliBreakpointSummary(target);
            Task running = CliBreakpointOperator.RunAsync(
                target,
                new CliConsole(Stream.Null, notices, token => commands.Reader.ReadAsync(token)),
                lifetime,
                summary);
            try
            {
                string requestNotice = await notices.Lines.Reader.ReadAsync(limit.Token);
                string responseNotice = await notices.Lines.Reader.ReadAsync(limit.Token);
                Assert.Contains("(Request 1,", requestNotice, StringComparison.Ordinal);
                Assert.Contains(
                    "(Forwarded response to already sent request 2,",
                    responseNotice,
                    StringComparison.Ordinal);

                await commands.Writer.WriteAsync("resume-all", limit.Token);
                string acknowledgement = await notices.Lines.Reader.ReadAsync(limit.Token);
                Assert.Contains("2 accepted; 0 skipped", acknowledgement, StringComparison.Ordinal);
                Assert.Equal(
                    [BreakpointWaitStatus.Resumed, BreakpointWaitStatus.Resumed],
                    await Task.WhenAll(waiting).WaitAsync(limit.Token));
                CliBreakpointReport report = summary.Snapshot();
                Assert.Equal(["Request", "OriginResponse"], report.Phases.Select(phase => phase.Stage));
                Assert.All(
                    report.Phases,
                    phase => Assert.Equal((1, 1, 0), (phase.Paused, phase.Resumed, phase.Aborted)));
                Assert.Equal((0, 0), (report.Skipped, report.RefusedEdits));
            }
            finally
            {
                await lifetime.CancelAsync();
                await queue.StopAcceptingAndDrainAsync();
                await running;
            }
        }

        private sealed class LineNotices : StringWriter
        {
            internal Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();

            public override void WriteLine(string line)
            {
                base.WriteLine(line);
                Lines.Writer.TryWrite(line);
            }
        }

        private sealed class OperatorNotices : StringWriter
        {
            internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Channel<PausedNotice> Paused { get; } = Channel.CreateUnbounded<PausedNotice>();
            internal Channel<string> EditRefusals { get; } = Channel.CreateUnbounded<string>();

            public override void WriteLine(string line)
            {
                base.WriteLine(line);
                if (line.StartsWith("xmat: explicit proxy listening;", StringComparison.Ordinal)) Ready.TrySetResult();
                if (line.StartsWith("xmat: paused ", StringComparison.Ordinal))
                {
                    string[] words = line.Split(' ');
                    Paused.Writer.TryWrite(new(
                        Guid.ParseExact(words[2], "N"),
                        long.Parse(words[4], System.Globalization.CultureInfo.InvariantCulture),
                        words.Length > 12 && words[5] == "capture"
                            ? Guid.ParseExact(words[6], "N")
                            : null,
                        words.Length > 12 && words[5] == "capture"
                            ? long.Parse(words[8], System.Globalization.CultureInfo.InvariantCulture)
                            : null,
                        words.Length > 12 && words[5] == "capture"
                            ? Guid.ParseExact(words[10], "N")
                            : null,
                        words.Length > 12 && words[5] == "capture"
                            ? long.Parse(words[12], System.Globalization.CultureInfo.InvariantCulture)
                            : null));
                }
                if (line.StartsWith("xmat: breakpoint edit refused:", StringComparison.Ordinal))
                {
                    EditRefusals.Writer.TryWrite(line);
                }
            }
        }

        private sealed record PausedNotice(
            Guid Id,
            long Revision,
            Guid? CaptureId,
            long? CaptureEpoch,
            Guid? RunId,
            long? Generation);

        private sealed class BrokenReadinessWriter(bool failFlush) : StringWriter
        {
            internal bool Failed { get; private set; }

            public override void WriteLine(string line)
            {
                if (!failFlush)
                {
                    Failed = true;
                    throw new IOException();
                }
            }

            public override void Flush()
            {
                Failed = true;
                throw new ObjectDisposedException(nameof(BrokenReadinessWriter));
            }
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task ReadinessFailureCancelsOnlyCapturesThatRequireAnOperator(bool breakpoint, bool failFlush)
        {
            using var directory = new CliTestDirectory();
            int port = AvailablePort();
            string output = Path.Join(directory.Root, "capture.xmatcap");
            string[] args = ["capture", "--port", port.ToString(), "--duration-seconds", "1", "--out", output];
            if (breakpoint) args = [.. args, "--break-request", "http://127.0.0.1/sample"];
            using var writer = new BrokenReadinessWriter(failFlush);
            var commands = Channel.CreateUnbounded<string>();
            var console = new CliConsole(Stream.Null, writer, token => commands.Reader.ReadAsync(token));
            var report = await CliCaptureCommand.RunAsync(CliCommandLine.Parse(args).Request, "test", console, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(writer.Failed);
            Assert.Equal(breakpoint ? CliExitCodes.Cancelled : 0, report.ExitCode);
            if (breakpoint) Assert.Empty(directory.Entries());
            else Assert.True(File.Exists(output));
            AssertListenerReleased(port);
        }

        [Fact]
        public async Task TerminalBreakpointEditChangesTheForwardedRequest()
        {
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/terminal-edit");
            string output = Path.Join(directory.Root, "capture.xmatcap");
            string patch = Path.Join(directory.Root, "edit patch.json");
            File.WriteAllText(
                patch,
                """
                {
                  "version": 1,
                  "request": {
                    "headers": {
                      "set": [{ "name": "X-Edited", "values": ["yes"] }]
                    },
                    "body": {
                      "representation": "identity",
                      "mediaType": "text/plain",
                      "base64": "Y2hhbmdlZA=="
                    }
                  }
                }
                """);
            int port = AvailablePort();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var notices = new OperatorNotices();
            using var stdout = new MemoryStream();
            var commands = Channel.CreateUnbounded<string>();
            var console = new CliConsole(
                stdout,
                TextWriter.Synchronized(notices),
                token => commands.Reader.ReadAsync(token));
            string[] args =
            [
                "capture",
                "--port",
                port.ToString(),
                "--duration-seconds",
                "4",
                "--out",
                output,
                "--break-request",
                url,
            ];
            var parsed = CliCommandLine.Parse(args);
            Assert.True(parsed.Succeeded);
            Task<CliReport> run = CliCaptureCommand.RunAsync(
                parsed.Request,
                "terminal-edit",
                console,
                limit.Token);
            try
            {
                await notices.Ready.Task.WaitAsync(limit.Token);
                using HttpClient client = Client(port);
                Task<HttpResponseMessage> sending = client.PostAsync(
                    url,
                    new ByteArrayContent("original"u8.ToArray()),
                    limit.Token);
                PausedNotice pause = await notices.Paused.Reader.ReadAsync(limit.Token);
                Assert.DoesNotContain("type edit", notices.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.NotNull(pause.CaptureId);
                Assert.NotNull(pause.CaptureEpoch);
                Assert.NotNull(pause.RunId);
                Assert.NotNull(pause.Generation);

                commands.Writer.TryWrite($"edit {pause.Id:N} {pause.Revision} \"{patch}\"");

                using HttpResponseMessage response = await sending.WaitAsync(limit.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                ObservedRequest request = Assert.Single(origin.Requests);
                Assert.Equal("changed", Encoding.UTF8.GetString(request.Body));
                Assert.Equal("yes", request.Headers["X-Edited"]);
                CliReport completed = await run.WaitAsync(limit.Token);
                Assert.Equal(0, completed.ExitCode);
                Assert.Equal(0, completed.Breakpoints.RefusedEdits);
                Assert.True(
                    notices.ToString().Split(pause.CaptureId.Value.ToString("N")).Length >= 3,
                    "The pause and accepted edit must report the same capture identity.");
                using var capture = new SqLtReadonlyDatabase(output);
                IDataRecord row = Assert.Single(
                    capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                Assert.Equal(
                    Convert.ToBase64String("changed"u8),
                    row.Str(WebServiceCaptureMethod.FieldKey_RequestBody));
                Assert.Contains(
                    "X-Edited: yes",
                    row.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders),
                    StringComparison.Ordinal);
                Assert.Equal(
                    Convert.ToBase64String("original"u8),
                    row.Str(BreakpointEditEvidenceFields.OriginalRequestBody));
                Assert.Equal(
                    Convert.ToBase64String("changed"u8),
                    row.Str(BreakpointEditEvidenceFields.EffectiveRequestBody));
                Assert.Equal(
                    ResponseIntervention.BreakpointEdited,
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
            }
            finally
            {
                limit.Cancel();
                _ = await run;
            }
        }

        [Fact]
        public async Task TerminalBreakpointEditRecordsEffectiveResponseAndEvidence()
        {
            using var directory = new CliTestDirectory();
            await using var origin = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("original-response"));
            string url = origin.Origin + "/terminal-response-edit";
            string output = Path.Join(directory.Root, "capture.xmatcap");
            string patch = Path.Join(directory.Root, "response-edit.json");
            File.WriteAllText(
                patch,
                """
                {
                  "version": 1,
                  "response": {
                    "statusCode": 201,
                    "reason": "Edited",
                    "body": {
                      "representation": "identity",
                      "mediaType": "text/plain",
                      "base64": "ZWRpdGVkLXJlc3BvbnNl"
                    }
                  }
                }
                """);
            int port = AvailablePort();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var notices = new OperatorNotices();
            var commands = Channel.CreateUnbounded<string>();
            var console = new CliConsole(
                Stream.Null,
                TextWriter.Synchronized(notices),
                token => commands.Reader.ReadAsync(token));
            CliRequest request = CliCommandLine.Parse(
                [
                    "capture",
                    "--port",
                    port.ToString(),
                    "--duration-seconds",
                    "4",
                    "--out",
                    output,
                    "--break-origin-response",
                    url,
                ]).Request;
            Task<CliReport> run = CliCaptureCommand.RunAsync(
                request,
                "terminal-response-edit",
                console,
                limit.Token);
            try
            {
                await notices.Ready.Task.WaitAsync(limit.Token);
                using HttpClient client = Client(port);
                Task<HttpResponseMessage> sending = client.GetAsync(url, limit.Token);
                PausedNotice pause = await notices.Paused.Reader.ReadAsync(limit.Token);
                commands.Writer.TryWrite(
                    $"edit {pause.Id:N} {pause.Revision} \"{patch}\"");

                using HttpResponseMessage response = await sending.WaitAsync(limit.Token);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal("edited-response", await response.Content.ReadAsStringAsync(limit.Token));
                Assert.Equal(0, (await run.WaitAsync(limit.Token)).ExitCode);
                using var capture = new SqLtReadonlyDatabase(output);
                IDataRecord row = Assert.Single(
                    capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                Assert.Equal("201", row.Str(WebServiceCaptureMethod.FieldKey_RequestStatus));
                Assert.Equal(
                    Convert.ToBase64String("edited-response"u8),
                    row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody));
                Assert.Equal(
                    Convert.ToBase64String("original-response"u8),
                    row.Str(BreakpointEditEvidenceFields.OriginalResponseBody));
                Assert.Equal(
                    Convert.ToBase64String("edited-response"u8),
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseBody));
                Assert.Equal(
                    ResponseIntervention.BreakpointEdited,
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
            }
            finally
            {
                limit.Cancel();
                _ = await run;
            }
        }

        [Fact]
        public async Task TerminalBreakpointEditRefusalPrintsReasonAndOperatorContinues()
        {
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/terminal-edit-refusal");
            string output = Path.Join(directory.Root, "capture.xmatcap");
            int port = AvailablePort();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var notices = new OperatorNotices();
            using var stdout = new MemoryStream();
            var commands = Channel.CreateUnbounded<string>();
            var console = new CliConsole(
                stdout,
                TextWriter.Synchronized(notices),
                token => commands.Reader.ReadAsync(token));
            string[] args =
            [
                "capture",
                "--port",
                port.ToString(),
                "--duration-seconds",
                "4",
                "--out",
                output,
                "--break-request",
                url,
            ];
            var parsed = CliCommandLine.Parse(args);
            Assert.True(parsed.Succeeded);
            Task<CliReport> run = CliCaptureCommand.RunAsync(
                parsed.Request,
                "terminal-edit-refusal",
                console,
                limit.Token);
            try
            {
                await notices.Ready.Task.WaitAsync(limit.Token);
                using HttpClient client = Client(port);
                Task<HttpResponseMessage> sending = client.GetAsync(url, limit.Token);
                PausedNotice pause = await notices.Paused.Reader.ReadAsync(limit.Token);
                string refusedPatch = Path.Join(directory.Root, "refused patch.json");
                File.WriteAllText(
                    refusedPatch,
                    """
                    {
                      "version": 1,
                      "request": {
                        "headers": {
                          "set": [{ "name": "Host", "values": ["other.test"] }]
                        }
                      }
                    }
                    """);

                commands.Writer.TryWrite(
                    $"edit {pause.Id:N} {pause.Revision} \"{refusedPatch}\"");
                string refusal = await notices.EditRefusals.Reader.ReadAsync(limit.Token);

                Assert.Contains("refused:", refusal, StringComparison.Ordinal);
                Assert.True(refusal.Length > "xmat: breakpoint edit refused: .".Length);
                Assert.False(sending.IsCompleted);
                commands.Writer.TryWrite($"resume {pause.Id:N}");
                using HttpResponseMessage response = await sending.WaitAsync(limit.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                CliReport completed = await run.WaitAsync(limit.Token);
                Assert.Equal((0, 1), (
                    completed.Breakpoints.Skipped,
                    completed.Breakpoints.RefusedEdits));
            }
            finally
            {
                limit.Cancel();
                _ = await run;
            }
        }

        [Theory]
        [InlineData("decide", "--break-request")]
        [InlineData("eof", "--break-request")]
        [InlineData("expiry", "--break-request")]
        [InlineData("decide", "--break-mock-response")]
        [InlineData("eof", "--break-mock-response")]
        [InlineData("expiry", "--break-mock-response")]
        [InlineData("decide", "--break-origin-response")]
        [InlineData("eof", "--break-origin-response")]
        [InlineData("expiry", "--break-origin-response")]
        public async Task TerminalBreakpointDecisionsAndCaptureEndReachForegroundCapture(string action, string mode)
        {
            bool mock = mode == "--break-mock-response";
            bool originReply = mode == "--break-origin-response";
            using var directory = new CliTestDirectory();
            await using var origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/secret-canary");
            string output = Path.Join(directory.Root, "capture.xmatcap");
            int port = AvailablePort();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var notices = new OperatorNotices();
            using var stdout = new MemoryStream();
            var commands = Channel.CreateUnbounded<string>();
            var console = new CliConsole(stdout, TextWriter.Synchronized(notices), token => commands.Reader.ReadAsync(token));
            string[] args = ["capture", "--port", port.ToString(), "--duration-seconds",
                action == "eof" ? "60" : "4", "--out", output, mode, url];
            const string mockBody = "synthetic held reply";
            var rule = new AutoResponderRule(url, "POST", 201, "", mockBody, 0);
            if (mock)
            {
                var rules = new AutoResponderRules();
                rules.Add(rule);
                string path = Path.Join(directory.Root, "rules.json");
                File.WriteAllText(path, rules.Export());
                args = [.. args, "--autoresponder", path];
            }
            var parsed = CliCommandLine.Parse(args);
            Assert.True(parsed.Succeeded);
            Task<CliReport> run = CliCaptureCommand.RunAsync(parsed.Request, "test", console, limit.Token);
            try
            {
                await notices.Ready.Task.WaitAsync(limit.Token);
                using HttpClient client = Client(port);
                Task<HttpResponseMessage> first = client.PostAsync(url, DroppedRequests.EmptyBody(), limit.Token);
                Guid id = (await notices.Paused.Reader.ReadAsync(limit.Token)).Id;
                Assert.Equal(originReply ? 1 : 0, origin.Requests.Count);
                if (action == "eof" || action == "expiry")
                {
                    if (action == "eof") commands.Writer.TryWrite(null);
                    await DroppedRequests.AssertClosedWithoutReplyAsync(first);
                    Assert.Equal(action == "eof" ? CliExitCodes.Cancelled : 0, (await run.WaitAsync(limit.Token)).ExitCode);
                    Assert.Equal(originReply ? 1 : 0, origin.Requests.Count);
                    if (action == "eof")
                        Assert.Equal(mock ? new[] { "rules.json" } : Array.Empty<string>(), directory.Entries());
                    else
                    {
                        using var capture = new SqLtReadonlyDatabase(output);
                        var row = Assert.Single(capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                        Assert.True(string.IsNullOrEmpty(row.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp)));
                        Assert.True(string.IsNullOrEmpty(row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody)));
                        Assert.True(string.IsNullOrEmpty(row.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders)));
                    }
                }
                else
                {
                    commands.Writer.TryWrite($"abort {id:N}");
                    using (var response = await first) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                    Task<HttpResponseMessage> second = client.PostAsync(url, null, limit.Token);
                    Guid next = (await notices.Paused.Reader.ReadAsync(limit.Token)).Id;
                    commands.Writer.TryWrite($"resume {id:N}");
                    commands.Writer.TryWrite($"resume {next:N}");
                    using (var response = await second)
                    {
                        Assert.Equal(mock ? HttpStatusCode.Created : HttpStatusCode.OK, response.StatusCode);
                        if (mock) Assert.Equal(mockBody, await response.Content.ReadAsStringAsync(limit.Token));
                    }
                    Assert.Equal(mock ? 0 : originReply ? 2 : 1, origin.Requests.Count);
                    CliReport completed = await run.WaitAsync(limit.Token);
                    Assert.Equal(0, completed.ExitCode);
                    CliBreakpointReport breakpoints = completed.Breakpoints;
                    CliBreakpointPhaseReport phase = Assert.Single(breakpoints.Phases);
                    Assert.Equal(originReply ? "OriginResponse" : mock ? "MockResponse" : "Request", phase.Stage);
                    Assert.Equal((2, 1, 1, 1), (phase.Paused, phase.Resumed, phase.Aborted, breakpoints.Skipped));
                    string reportJson = Encoding.UTF8.GetString(CliJson.Serialize(completed));
                    using JsonDocument reportDocument = JsonDocument.Parse(reportJson);
                    JsonElement breakpointJson = reportDocument.RootElement
                        .GetProperty("capture")
                        .GetProperty("breakpoints");
                    Assert.Equal(0, breakpointJson.GetProperty("refusedEdits").GetInt32());
                    Assert.DoesNotContain(id.ToString("N"), reportJson, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(next.ToString("N"), reportJson, StringComparison.OrdinalIgnoreCase);
                    using var capture = new SqLtReadonlyDatabase(output);
                    var rows = capture.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords.ToArray();
                    var aborted = Assert.Single(rows, row => row.Str(WebProxyCaptureSchema.ResponseInterventionField) == "breakpoint-aborted");
                    Assert.Equal("403", aborted.Str(WebServiceCaptureMethod.FieldKey_RequestStatus));
                    Assert.True(string.IsNullOrEmpty(aborted.Str(WebServiceCaptureMethod.FieldKey_ResponseBody)));
                    if (mock)
                    {
                        var delivered = Assert.Single(rows, row =>
                            WebProxyCaptureSchema.ReadResponseIntervention(row) == ResponseIntervention.ForAutoResponder(rule.Id));
                        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes(mockBody)),
                            delivered.Str(WebServiceCaptureMethod.FieldKey_ResponseBody));
                    }
                    if (originReply)
                    {
                        var delivered = Assert.Single(rows, row => row.Str(WebServiceCaptureMethod.FieldKey_RequestStatus) == "200");
                        Assert.Equal(Convert.ToBase64String("origin-ok"u8), delivered.Str(WebServiceCaptureMethod.FieldKey_ResponseBody));
                        Assert.False(string.IsNullOrEmpty(delivered.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp)));
                        Assert.Equal(ResponseIntervention.None, WebProxyCaptureSchema.ReadResponseIntervention(delivered));
                    }
                    Assert.Contains("no such pending pause", notices.ToString());
                }
                Assert.DoesNotContain("secret-canary", notices.ToString());
                Assert.DoesNotContain(mockBody, notices.ToString());
                AssertListenerReleased(port);
            }
            finally
            {
                await limit.CancelAsync();
                await run;
            }
        }

        private static void AssertListenerReleased(int port)
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
        }
    }
}
