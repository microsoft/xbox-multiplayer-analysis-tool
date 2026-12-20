// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XMAT.Cli;
using XMAT.Operations.Replay;
using XMAT.Tests.Proxy;
using XMAT.Tests.Replay;
using Xunit.Abstractions;

namespace XMAT.Tests.Cli
{
    [Collection(IsolatedProxyTests.Name)]
    public class XmatCodeTests(ITestOutputHelper testOutput)
    {
        private const string Canary = "XMATCODECANARY52";

        [Fact]
        public async Task Code_RefusesWithoutConsent_BeforeReadingAnythingOrReservingOutput()
        {
            using var directory = new CliTestDirectory();
            string root = directory.Root;
            string capture = ReplayCaptures.WriteSaz(
                root, "capture.saz", new CapturedExchange("GET", "http://127.0.0.1:9/x"));
            string requestFile = Path.Join(root, "request.json");
            string bodyFile = Path.Join(root, "body.bin");
            File.WriteAllText(requestFile, "{}");
            File.WriteAllBytes(bodyFile, [1]);

            var runs = new List<XmatRun>();
            using (new FileStream(capture, FileMode.Open, FileAccess.Read, FileShare.None))
            using (new FileStream(requestFile, FileMode.Open, FileAccess.Read, FileShare.None))
            using (new FileStream(bodyFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                runs.Add(await XmatProcess.RunAsync(
                    root, "code", capture, "--request", "1", "--body-file", bodyFile, "--language", "python",
                    "--out", "out"));
                runs.Add(await XmatProcess.RunAsync(
                    root, "code", "--request-file", requestFile, "--allow-origin-change", "--language", "csharp",
                    "--out", "out"));
                runs.Add(await XmatProcess.RunAsync(
                    root, "code", "--url", "http://127.0.0.1:9/x", "--language", "powershell", "--out", "out"));
            }

            foreach (XmatRun run in runs)
            {
                CliAssert.ExitCode(3, run);
                Assert.Equal(new[] { CodeExportCodes.ConsentRequired }, run.ErrorCodes());
                Assert.Empty(run.Json().GetProperty("artifacts").EnumerateArray());
            }

            Assert.Equal(new[] { "body.bin", "capture.saz", "request.json" }, directory.Entries());
        }

        [Theory]
        [InlineData("cli.usage.missing-option", "")]
        [InlineData("cli.usage.invalid-value", "--language ruby")]
        [InlineData("cli.usage.invalid-value", "--language PowerShell")]
        [InlineData("cli.usage.invalid-value", "--language python --http-version 2")]
        [InlineData("cli.usage.unsupported-option", "--language csharp --repeat 2")]
        [InlineData("cli.usage.unsupported-option", "--language powershell --proxy http://127.0.0.1:9")]
        [InlineData(
            "cli.usage.unsupported-option",
            "--language python --managed-proxy 3f2504e0-4f89-41d3-9a0c-0305e82c3301 --allow-managed-proxy")]
        public async Task Code_TakesOneOfItsLanguages_AndNoOptionThatOnlyASendUses(string code, string options)
        {
            using var directory = new CliTestDirectory();

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root,
                new[] { "code", "--url", "https://127.0.0.1:9/x", "--include-sensitive", "--out", "out" }
                    .Concat(options.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .ToArray());

            CliAssert.ExitCode(CliExitCodes.Usage, run);
            Assert.Equal(new[] { code }, run.ErrorCodes());
            Assert.Empty(directory.Entries());
        }

        [Theory]
        [InlineData("powershell", ".ps1", "PowerShell", "7.4")]
        [InlineData("csharp", ".cs", ".NET SDK", "10.0")]
        [InlineData("python", ".py", "Python", "3.10")]
        public async Task Code_PublishesAProgramPerRequest_AndABodyFilePerBody_WithOutputThatHoldsNoCapturedValue(
            string language, string extension, string runtime, string version)
        {
            using var directory = new CliTestDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            byte[] secret = Encoding.UTF8.GetBytes($"{{\"secret\":\"{Canary}\"}}");
            byte[] body = [.. secret, 0, 0xFF, 0x0D, 0x0A];
            string input = ReplayCaptures.WriteSaz(
                directory.Root,
                "capture.saz",
                new CapturedExchange(
                    "POST",
                    server.Origin + $"/item?token={Canary}",
                    $"Authorization: Bearer {Canary}\r\nContent-Type: application/json\r\n",
                    body),
                new CapturedExchange("GET", server.Origin + "/read", "Accept: application/json\r\n"));
            string inputHash = CliAssert.Sha256(input);
            GuiStorageProbe gui = GuiStorageProbe.Capture();

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "code", input, "--request", "all", "--language", language, "--include-sensitive",
                "--out", "out");

            CliAssert.ExitCode(0, run);
            string output = Path.Join(directory.Root, "out");
            string first = "code/00001" + extension;
            string second = "code/00002" + extension;
            Assert.Equal(
                new[] { "bodies/00001.bin", first, second, "summary.json" }.Order(StringComparer.Ordinal),
                Directory.GetFiles(output, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(output, file).Replace('\\', '/'))
                    .Order(StringComparer.Ordinal));
            Assert.Equal(body, File.ReadAllBytes(Path.Join(output, "bodies", "00001.bin")));
            string firstCode = File.ReadAllText(Path.Join(output, first));
            string secondCode = File.ReadAllText(Path.Join(output, second));
            CodeLanguage parsed = CodeExports.Language(language);
            Assert.Contains(CodeExports.Literal(parsed, "../bodies/00001.bin"), firstCode, StringComparison.Ordinal);
            Assert.Contains(Convert.ToHexString(SHA256.HashData(body)), firstCode, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(CodeExports.Literal(parsed, "Bearer " + Canary), firstCode, StringComparison.Ordinal);
            Assert.DoesNotContain("bodies", secondCode, StringComparison.Ordinal);
            Assert.DoesNotContain("curl", firstCode + secondCode, StringComparison.OrdinalIgnoreCase);

            JsonElement json = run.Json();
            JsonElement source = json.GetProperty("input");
            Assert.Equal(
                ("saz", inputHash), (source.GetProperty("kind").GetString(), source.GetProperty("sha256").GetString()));
            Assert.Equal(
                new[] { ("summary", "summary.json"), ("code", "code"), ("bodies", "bodies") },
                json.GetProperty("artifacts").EnumerateArray().Select(
                    artifact => (artifact.GetProperty("kind").GetString(), artifact.GetProperty("path").GetString())));
            Assert.Equal(language, json.GetProperty("options").GetProperty("language").GetString());
            JsonElement needs = json.GetProperty("runtime");
            Assert.Equal(
                (runtime, version),
                (needs.GetProperty("name").GetString(), needs.GetProperty("minimumVersion").GetString()));
            JsonElement[] programs = json.GetProperty("programs").EnumerateArray().ToArray();
            Assert.Equal(2, programs.Length);
            Assert.Equal(
                (1, (long?)1, first, "bodies/00001.bin", (long)body.Length, "auto", 1, 1), Describe(programs[0]));
            Assert.Equal((2, (long?)2, second, (string)null, 0L, "auto", 0, 0), Describe(programs[1]));

            string summary = File.ReadAllText(Path.Join(output, "summary.json"));
            using (JsonDocument document = JsonDocument.Parse(summary))
            {
                JsonElement root = document.RootElement;
                Assert.Equal(CliCodeCommand.SummarySchema, root.GetProperty("schema").GetString());
                Assert.Equal(language, root.GetProperty("options").GetProperty("language").GetString());
                Assert.Equal(needs.GetRawText(), root.GetProperty("runtime").GetRawText());
                Assert.Equal(programs.Select(Describe), root.GetProperty("programs").EnumerateArray().Select(Describe));
            }

            foreach (string text in new[] { run.Stdout, run.Stderr, summary })
            {
                Assert.DoesNotContain(Canary, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Authorization", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(server.Origin, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(directory.Name, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Equal(0, server.Connections);
            CliAssert.OnlyCurrentUserCanOpen(output);
            CliAssert.NoStagingFolders(directory.Root);
            Assert.Equal(inputHash, CliAssert.Sha256(input));
            gui.AssertUnchanged();
        }

        [Fact]
        public async Task Code_RefusesWhatTheCodeWouldNotSendAsXmatDoes_AndPublishesNothing()
        {
            using var directory = new CliTestDirectory();
            string root = directory.Root;
            string input = ReplayCaptures.WriteSaz(
                root,
                "capture.saz",
                new CapturedExchange("GET", "http://127.0.0.1:9/read", "Accept: application/json\r\n"));
            string bodyFile = Path.Join(root, "body.bin");
            File.WriteAllBytes(bodyFile, [1, 2, 3]);
            XmatRun saved = await XmatProcess.RunAsync(
                root, "save-request", "--url", "https://127.0.0.1:9/x", "--out", "template");
            CliAssert.ExitCode(0, saved);
            string template = Path.Join(root, "template", "requests", "00001.json");

            (string Code, string Language, string[] Args)[] refusals =
            {
                (CodeExportCodes.Unsupported, "python", new[] { "--url", "https://127.0.0.1:9/x" }),
                (CodeExportCodes.Unsupported, "csharp", new[] { "--url", "http://127.0.0.1:9/item/#" }),
                (CodeExportCodes.HeadBody, "powershell",
                    new[] { "--url", "http://127.0.0.1:9/x", "--method", "HEAD", "--body-file", bodyFile }),
                ("replay.request.control-header", "python",
                    new[] { "--url", "http://127.0.0.1:9/x", "--header", "X-OverrideHost: a.test" }),
                ("replay.request.incomplete", "csharp", new[] { "--request-file", template }),
                ("replay.policy.origin-change", "powershell",
                    new[] { input, "--request", "1", "--url", "http://127.0.0.2:9/read" }),
            };
            foreach ((string code, string language, string[] args) in refusals)
            {
                XmatRun refused = await XmatProcess.RunAsync(
                    root,
                    args.Prepend("code")
                        .Concat(new[] { "--language", language, "--include-sensitive", "--out", "refused" })
                        .ToArray());

                CliAssert.ExitCode(3, refused);
                Assert.Equal(new[] { code }, refused.ErrorCodes());
                Assert.False(Directory.Exists(Path.Join(root, "refused")), code);
            }

            CliAssert.ExitCode(
                0,
                await XmatProcess.RunAsync(
                    root, "code", "--url", "https://127.0.0.1:9/x", "--language", "python", "--http-version", "1.1",
                    "--include-sensitive", "--out", "python"));
            CliAssert.ExitCode(
                0,
                await XmatProcess.RunAsync(
                    root, "code", "--url", "https://127.0.0.1:9/x", "--language", "csharp", "--http-version", "2",
                    "--include-sensitive", "--out", "csharp"));
            string csharp = File.ReadAllText(Path.Join(root, "csharp", "summary.json"));
            using (JsonDocument summary = JsonDocument.Parse(csharp))
            {
                JsonElement program = Assert.Single(summary.RootElement.GetProperty("programs").EnumerateArray());
                Assert.Equal("2", program.GetProperty("httpVersion").GetString());
            }

            CliAssert.NoStagingFolders(root);
        }

        [Theory]
        [InlineData(64 * 1024 * 1024, 0)]
        [InlineData(64 * 1024 * 1024 + 1, 3)]
        public async Task Code_HoldsABodyFileTo64MiB(int length, int exitCode)
        {
            using var directory = new CliTestDirectory();
            string body = Path.Join(directory.Root, "body.bin");
            using (FileStream file = File.Create(body))
            {
                file.SetLength(length);
            }

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "code", "--url", "http://127.0.0.1:9/upload", "--method", "PUT", "--body-file", body,
                "--language", "python", "--include-sensitive", "--out", "out");

            CliAssert.ExitCode(exitCode, run);
            string published = Path.Join(directory.Root, "out", "bodies", "00001.bin");
            if (exitCode == 0)
            {
                Assert.Equal(CliAssert.Sha256(body), CliAssert.Sha256(published));
            }
            else
            {
                Assert.Equal(new[] { ReplayBodyFile.TooLargeCode }, run.ErrorCodes());
                Assert.Equal(new[] { "body.bin" }, directory.Entries());
            }
        }

        [Theory]
        [InlineData("line-break")]
        [InlineData("pipe")]
        public async Task Code_RefusesAnOutFolderThatIsNoPlainName(string kind)
        {
            using var directory = new CliTestDirectory();

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "code", "--url", "http://127.0.0.1:9/x", "--language", "csharp", "--include-sensitive",
                "--out", kind == "pipe" ? "out|x" : "out\r\nx");

            CliAssert.ExitCode(CliExitCodes.Usage, run);
            Assert.Equal(new[] { "cli.usage.invalid-value" }, run.ErrorCodes());
            Assert.Empty(directory.Entries());
        }

        [Fact]
        public async Task Code_ThatRefusesOneRequest_PublishesNone()
        {
            using var directory = new CliTestDirectory();
            string input = ReplayCaptures.WriteSaz(
                directory.Root,
                "capture.saz",
                new CapturedExchange("GET", "http://127.0.0.1:9/first"),
                new CapturedExchange("GET", "https://127.0.0.1:9/second"));

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "code", input, "--request", "all", "--language", "python", "--include-sensitive",
                "--out", "out");

            CliAssert.ExitCode(3, run);
            Assert.Equal(new[] { CodeExportCodes.Unsupported }, run.ErrorCodes());
            Assert.Empty(run.Json().GetProperty("artifacts").EnumerateArray());
            Assert.Equal(new[] { "capture.saz" }, directory.Entries());
            CliAssert.NoStagingFolders(directory.Root);
        }

        [Theory]
        [InlineData("powershell", ".ps1")]
        [InlineData("csharp", ".cs")]
        [InlineData("python", ".py")]
        public async Task Code_ExportsTheResolvedBytesOfIncludeTokens_AndNeverATokenOrItsPath(
            string language, string extension)
        {
            using var directory = new CliTestDirectory();
            string root = directory.Root;
            string part = Path.Join(root, "xmat-include-part.bin");
            byte[] included = [0, 1, 2, 0xFF];
            File.WriteAllBytes(part, included);
            string template = Path.Join(root, "template.txt");
            string tokens = "a" + IncludeTestSupport.Token(part) + "b";
            File.WriteAllText(template, tokens, new UTF8Encoding(false));
            string[] common =
            [
                "code", "--url", "http://127.0.0.1:9/upload", "--method", "POST", "--body-file", template,
                "--language", language, "--include-sensitive",
            ];

            XmatRun resolved = await XmatProcess.RunAsync(
                root, [.. common, "--expand-includes", "--allow-include", part, "--out", "resolved"]);
            XmatRun literal = await XmatProcess.RunAsync(root, [.. common, "--out", "literal"]);

            CliAssert.ExitCode(0, resolved);
            CliAssert.ExitCode(0, literal);
            Assert.Equal(
                IncludeTestSupport.Concat("a"u8.ToArray(), included, "b"u8.ToArray()),
                File.ReadAllBytes(Path.Join(root, "resolved", "bodies", "00001.bin")));
            Assert.Equal(
                Encoding.UTF8.GetBytes(tokens), File.ReadAllBytes(Path.Join(root, "literal", "bodies", "00001.bin")));
            foreach (string folder in new[] { "resolved", "literal" })
            {
                string code = File.ReadAllText(Path.Join(root, folder, "code", "00001" + extension));
                Assert.DoesNotContain("INCLUDE", code, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("xmat-include-part", code, StringComparison.OrdinalIgnoreCase);
            }
        }

        [PowerShellCodeFact]
        public Task Code_PublishedPowerShell_SendsTheCapturedRequest_WithItsBodyFile() =>
            PublishedCodeSendsTheCapturedRequestAsync("powershell", ".ps1");

        [CSharpCodeFact]
        public Task Code_PublishedCSharp_SendsTheCapturedRequest_WithItsBodyFile() =>
            PublishedCodeSendsTheCapturedRequestAsync("csharp", ".cs");

        [PythonCodeFact]
        public Task Code_PublishedPython_SendsTheCapturedRequest_WithItsBodyFile() =>
            PublishedCodeSendsTheCapturedRequestAsync("python", ".py");

        private async Task PublishedCodeSendsTheCapturedRequestAsync(string language, string extension)
        {
            CodeLanguage code = CodeExports.Language(language);
            testOutput.WriteLine(language + ": " + CodeRuntimes.Describe(code));
            using var directory = new CliTestDirectory();
            using var server = new RawLoopback();
            byte[] body = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
            string input = ReplayCaptures.WriteSaz(
                directory.Root,
                "capture.saz",
                new CapturedExchange(
                    "POST", server.Origin + "/upload?a=1", "Content-Type: application/octet-stream\r\n", body));
            CliAssert.ExitCode(
                0,
                await XmatProcess.RunAsync(
                    directory.Root, "code", input, "--request", "1", "--language", language, "--include-sensitive",
                    "--out", "out"));
            string program = Path.Join(directory.Root, "out", "code", "00001" + extension);

            Task<ReceivedRequest> received = server.AcceptAsync(timeoutSeconds: 300);
            JobRun run = await CodeRuntimes.RunAsync(code, program, directory.Root, log: testOutput.WriteLine);
            ReceivedRequest request = await received;

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Equal("POST /upload?a=1 HTTP/1.1", request.Lines[0]);
            Assert.Contains("Content-Type:application/octet-stream", request.Lines);
            Assert.Equal(body, request.Body);
        }

        private static (int Id, long? Request, string Code, string Body, long BodyBytes, string HttpVersion,
            int Headers, int QueryParameters) Describe(JsonElement program)
        {
            JsonElement request = program.GetProperty("request");
            JsonElement recognized = program.GetProperty("recognized");
            return (program.GetProperty("id").GetInt32(),
                request.ValueKind == JsonValueKind.Null ? null : request.GetInt64(),
                program.GetProperty("code").GetString(),
                program.GetProperty("body").GetString(),
                program.GetProperty("bodyBytes").GetInt64(),
                program.GetProperty("httpVersion").GetString(),
                recognized.GetProperty("headers").GetInt32(),
                recognized.GetProperty("queryParameters").GetInt32());
        }
    }
}
