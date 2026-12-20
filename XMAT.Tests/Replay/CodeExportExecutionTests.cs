// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Http;
using XMAT.Operations.Replay;
using XMAT.Tests.Cli;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using Xunit.Abstractions;

namespace XMAT.Tests.Replay
{
    public sealed class CodeExportExecutionTests(ITestOutputHelper output) : CodeExecutionTestBase(output)
    {
        private const string Python310Grammar =
            "import ast\r\nimport sys\r\n\r\nfor name in sys.argv[1:]:\r\n" +
            "    with open(name, encoding='utf-8') as source:\r\n" +
            "        ast.parse(source.read(), name, feature_version=(3, 10))\r\n" +
            "print(len(sys.argv) - 1)\r\n";

        public static TheoryData<string> WireCases => new(ReplayWireCases.Names);

        [PowerShellCodeTheory]
        [MemberData(nameof(WireCases))]
        public Task PowerShell_SendsWhatXmatSends(string name) =>
            SendsWhatXmatSendsAsync(CodeLanguage.PowerShell, name);

        [PythonCodeTheory]
        [MemberData(nameof(WireCases))]
        public Task Python_SendsWhatXmatSends(string name) => SendsWhatXmatSendsAsync(CodeLanguage.Python, name);

        [PowerShellCodeFact]
        public Task PowerShell_SendsHostileTextUnchanged() => HostileTextArrivesUnchangedAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public Task Python_SendsHostileTextUnchanged() => HostileTextArrivesUnchangedAsync(CodeLanguage.Python);

        [PowerShellCodeFact]
        public Task PowerShell_SendsNothing_WhenItsBodyFileChanged() =>
            ABodyFileThatChangedSendsNothingAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public Task Python_SendsNothing_WhenItsBodyFileChanged() =>
            ABodyFileThatChangedSendsNothingAsync(CodeLanguage.Python);

        [PowerShellCodeFact]
        public Task PowerShell_SendsTheBytesThatItChecked_AndNeverReadsItsBodyFileAgain() =>
            TheCheckedBytesAreSentAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public Task Python_SendsTheBytesThatItChecked_AndNeverReadsItsBodyFileAgain() =>
            TheCheckedBytesAreSentAsync(CodeLanguage.Python);

        [PowerShellCodeFact]
        public Task PowerShell_GoesDirect_WhereItsDefaultClientTakesTheEnvironmentsProxy() =>
            TheEnvironmentsProxiesChangeNothingAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public Task Python_GoesDirect_WhereItsDefaultClientTakesTheEnvironmentsProxy() =>
            TheEnvironmentsProxiesChangeNothingAsync(CodeLanguage.Python);

        [PowerShellCodeFact]
        public Task PowerShell_RefusesAnUntrustedServer() =>
            AnUntrustedServerGetsNoRequestAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public Task Python_RefusesAnUntrustedServer() => AnUntrustedServerGetsNoRequestAsync(CodeLanguage.Python);

        [PowerShellCodeFact]
        public Task PowerShell_RefusesAServerOfAnotherName() =>
            AServerOfAnotherNameGetsNoRequestAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public Task Python_RefusesAServerOfAnotherName() => AServerOfAnotherNameGetsNoRequestAsync(CodeLanguage.Python);

        [PowerShellCodeFact]
        public Task PowerShell_SendsOverTrustedHttps_AsXmatDoes() => TrustedHttpsArrivesAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public Task Python_SendsOverTrustedHttps_AsXmatDoes() => TrustedHttpsArrivesAsync(CodeLanguage.Python);

        [PowerShellCodeTheory]
        [InlineData("2")]
        [InlineData("auto")]
        public Task PowerShell_SendsHttp2_AsXmatDoes(string version) =>
            Http2ArrivesAsync(CodeLanguage.PowerShell, version);

        [PowerShellCodeFact]
        public Task PowerShell_NeverSendsHttp2OnlyOverHttp11() =>
            ExactHttp2NeverDowngradesAsync(CodeLanguage.PowerShell);

        [PythonCodeFact]
        public async Task Python_RefusesAChainThatEndsAtAnIntermediate()
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 intermediate = authority.CreateIntermediate();
            using X509Certificate2 leaf = authority.IssueServer(
                "127.0.0.1", [], [IPAddress.Loopback], issuer: intermediate);
            await using var server = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("xmat-ok"),
                new LoopbackTls(leaf, Intermediates: new X509Certificate2Collection { intermediate }));
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("GET", server.Origin + "/chain", "X-A: 1"), CodeLanguage.Python, ReplayHttpVersion.Http11);
            var trustsIntermediate = new CodeExportTestHooks(intermediate.ExportCertificatePem());
            string partial = CodeExports.WriteProgram(Folder, "intermediate", export, false, trustsIntermediate);
            string rooted = CodeExports.WriteProgram(Folder, "root", export, false, CodeExports.Trusting(authority));

            JobRun refused = await RunAsync(CodeLanguage.Python, partial);

            Assert.NotEqual(0, refused.ExitCode);
            Assert.Empty(server.Requests);

            JobRun trusted = await RunAsync(CodeLanguage.Python, rooted);

            Assert.True(trusted.ExitCode == 0, trusted.ToString());
            Assert.Equal("/chain", Assert.Single(server.Requests).Target);
        }

        [PythonCodeFact]
        public async Task Python_ExportedCode_IsPython310Code()
        {
            using var authority = new TestCertificateAuthority();
            CodeExport inline = await CodeExports.PrepareAsync(
                Draft("POST", "http://127.0.0.1:9/inline", "Content-Type: text/plain", "x"), CodeLanguage.Python);
            CodeExport file = await CodeExports.PrepareAsync(
                Draft("PUT", "https://127.0.0.1:9/file", "X-A: 1", bytes: [1, 2, 3]),
                CodeLanguage.Python,
                ReplayHttpVersion.Http11,
                inline: false);
            string control = Path.Join(Folder, "control.py");
            string grammar = Path.Join(Folder, "grammar.py");
            var utf8 = new UTF8Encoding(false);
            File.WriteAllText(control, DefaultClient(CodeLanguage.Python, "http://127.0.0.1:9/"), utf8);
            File.WriteAllText(grammar, Python310Grammar, utf8);
            string[] programs =
            [
                CodeExports.WriteProgram(Folder, "inline", inline, bodyFile: false),
                CodeExports.WriteProgram(Folder, "file", file, bodyFile: true),
                CodeExports.WriteProgram(Folder, "hooked", file, true, CodeExports.Trusting(authority)),
                control,
                grammar,
            ];
            Output.WriteLine(CodeRuntimes.Describe(CodeLanguage.Python));

            JobRun run = await JobProcess.RunAsync(
                CodeRuntimes.Python,
                [grammar, .. programs],
                Folder,
                JobProcess.CurrentEnvironment(),
                TimeSpan.FromSeconds(120));

            Output.WriteLine(run.ToString());
            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Equal(programs.Length.ToString(CultureInfo.InvariantCulture), run.Output.Trim());
        }

        [PowerShellCodeFact]
        public async Task WindowsPowerShell_RefusesTheScript_AndSendsNothing()
        {
            using var server = new RawLoopback();
            RequestReplayDraft draft = Draft("GET", server.Origin + "/old", "X-A: 1");
            CodeExport export = await CodeExports.PrepareAsync(draft, CodeLanguage.PowerShell);
            string program = CodeExports.WriteProgram(Folder, "windows-powershell", export, bodyFile: false);

            JobRun run = await RunAsync(CodeLanguage.PowerShell, program, host: CodeRuntimes.WindowsPowerShell);

            Assert.NotEqual(0, run.ExitCode);
            Assert.False(server.HasPendingConnection);
        }
    }

    [Collection(IsolatedProxyTests.Name)]
    public sealed class CSharpCodeExecutionTests(ITestOutputHelper output) : CodeExecutionTestBase(output)
    {
        public static TheoryData<string> WireCases => new(ReplayWireCases.Names);

        [CSharpCodeTheory]
        [MemberData(nameof(WireCases))]
        public Task CSharp_SendsWhatXmatSends(string name) => SendsWhatXmatSendsAsync(CodeLanguage.CSharp, name);

        [CSharpCodeFact]
        public Task CSharp_SendsHostileTextUnchanged() => HostileTextArrivesUnchangedAsync(CodeLanguage.CSharp);

        [CSharpCodeFact]
        public Task CSharp_SendsNothing_WhenItsBodyFileChanged() =>
            ABodyFileThatChangedSendsNothingAsync(CodeLanguage.CSharp);

        [CSharpCodeFact]
        public Task CSharp_SendsTheBytesThatItChecked_AndNeverReadsItsBodyFileAgain() =>
            TheCheckedBytesAreSentAsync(CodeLanguage.CSharp);

        [CSharpCodeFact]
        public Task CSharp_GoesDirect_WhereItsDefaultClientTakesTheEnvironmentsProxy() =>
            TheEnvironmentsProxiesChangeNothingAsync(CodeLanguage.CSharp);

        [CSharpCodeFact]
        public Task CSharp_RefusesAnUntrustedServer() => AnUntrustedServerGetsNoRequestAsync(CodeLanguage.CSharp);

        [CSharpCodeFact]
        public Task CSharp_RefusesAServerOfAnotherName() => AServerOfAnotherNameGetsNoRequestAsync(CodeLanguage.CSharp);

        [CSharpCodeFact]
        public Task CSharp_SendsOverTrustedHttps_AsXmatDoes() => TrustedHttpsArrivesAsync(CodeLanguage.CSharp);

        [CSharpCodeTheory]
        [InlineData("2")]
        [InlineData("auto")]
        public Task CSharp_SendsHttp2_AsXmatDoes(string version) => Http2ArrivesAsync(CodeLanguage.CSharp, version);

        [CSharpCodeFact]
        public Task CSharp_NeverSendsHttp2OnlyOverHttp11() => ExactHttp2NeverDowngradesAsync(CodeLanguage.CSharp);

        [CSharpCodeFact]
        public async Task CSharp_NamesEveryTypeInFull_AndSendsWhatXmatSendsWithoutImplicitUsings()
        {
            using var server = new RawLoopback(false, "xmat-ok");
            RequestReplayDraft draft = Draft(
                "POST",
                server.Origin + "/no-implicit-usings?q=1",
                "X-A: one\r\nContent-Type: application/octet-stream\r\nX-A: two",
                bytes: Enumerable.Range(0, 4096).Select(index => (byte)(index * 7)).ToArray());
            ReceivedRequest xmat = await SentByXmatAsync(server, draft, ReplayHttpVersion.Auto);
            CodeExport export = await CodeExports.PrepareAsync(draft, CodeLanguage.CSharp, inline: false);
            string program = CodeExports.WriteProgram(Folder, "no-implicit-usings", export, bodyFile: true);
            string text = File.ReadAllText(program);
            Assert.DoesNotMatch(@"(?m)^\s*(global\s+)?using\s+(static\s+)?[A-Za-z_][\w.]*\s*(=\s*[\w.]+\s*)?;", text);
            File.WriteAllText(program, "#:property ImplicitUsings=disable\r\n" + text, new UTF8Encoding(false));

            Task<ReceivedRequest> received = server.AcceptAsync(timeoutSeconds: 300);
            JobRun run = await RunAsync(CodeLanguage.CSharp, program);
            ReceivedRequest code = await received;

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Equal(xmat.Lines, code.Lines);
            Assert.Equal(xmat.Body, code.Body);
        }

        [CSharpCodeFact]
        public async Task CSharp_TheSdkNeverReachesATestsProxy_OnlyTheProgramDoes()
        {
            using var server = new RawLoopback();
            using var trap = new ProxyTrap();

            await TheControlReachesOnlyTheTrapAsync(CodeLanguage.CSharp, trap, server.Origin + "/direct");

            Assert.False(server.HasPendingConnection);
        }

        [CSharpCodeFact]
        public async Task CSharp_AProgramThatDoesNotBuild_FailsAsItsBuild_AndNeverRuns()
        {
            string program = Path.Join(Folder, "broken", "broken.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(program));
            File.WriteAllText(program, "System.Console.WriteLine(\"ran\")\r\n", new UTF8Encoding(false));

            CodeBuildException failure =
                await Assert.ThrowsAsync<CodeBuildException>(() => RunAsync(CodeLanguage.CSharp, program));

            Assert.StartsWith("C# build: ", failure.Message, StringComparison.Ordinal);
            Assert.Contains("CS1002", failure.Message, StringComparison.Ordinal);
            Assert.Null(failure.InnerException);
        }

        [CSharpCodeFact]
        public async Task CSharp_ABuildThatRunsOutOfTime_FailsAsItsBuild_NotAsTheProgram()
        {
            string folder = Path.Join(Folder, "slow");
            string program = Path.Join(folder, "slow.cs");
            Directory.CreateDirectory(folder);
            File.WriteAllText(program, "System.Console.WriteLine(1);\r\n", new UTF8Encoding(false));
            CodeRunPhase build = CodeRuntimes.Phases(CodeLanguage.CSharp, program)[0] with
            {
                Timeout = TimeSpan.FromMilliseconds(500),
            };
            var clock = Stopwatch.StartNew();

            CodeBuildException failure = await Assert.ThrowsAsync<CodeBuildException>(
                () => CodeRuntimes.BuildAsync(build, program, folder, Output.WriteLine));

            Assert.Equal("build", build.Name);
            Assert.IsType<TimeoutException>(failure.InnerException);
            Assert.StartsWith("C# build: ", failure.Message, StringComparison.Ordinal);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(40), clock.Elapsed.ToString());
            Directory.Delete(folder, recursive: true);
        }
    }

    public abstract class CodeExecutionTestBase : IDisposable
    {
        protected const string Hostile =
            "q' \" \\ $(Get-Date) ${env:PATH} `n ; & | < > %PATH% ^ ! {0} \\u0041 \\x41 \\N{BULLET} " +
            "''); exit 7; #\"); System.Environment.Exit(7); //'); raise SystemExit(7) # ends\\\\";

        protected const string Method = "PO'`$T|!";

        protected const string HostileName = "X-H`$'|!#%&*+.^_~";

        private readonly CliTestDirectory _directory = new();

        protected CodeExecutionTestBase(ITestOutputHelper output)
        {
            Output = output;
        }

        protected ITestOutputHelper Output { get; }

        protected string Folder => _directory.Root;

        public void Dispose()
        {
            _directory.Dispose();
            GC.SuppressFinalize(this);
        }

        private protected static RequestReplayDraft Draft(
            string method, string url, string headers, string text = null, byte[] bytes = null) =>
            ReplayWireCases.Draft(method, url, headers, text, bytes);

        private protected static string DefaultClient(CodeLanguage language, string url) => language switch
        {
            CodeLanguage.PowerShell =>
                "$response = Invoke-WebRequest -Uri '" + url + "'\r\n" +
                "[Console]::Out.WriteLine([int]$response.StatusCode)\r\n",
            CodeLanguage.CSharp =>
                "using var client = new System.Net.Http.HttpClient();\r\n" +
                "using var response = await client.GetAsync(\"" + url + "\");\r\n" +
                "System.Console.WriteLine((int)response.StatusCode);\r\n",
            _ =>
                "import urllib.request\r\n" +
                "with urllib.request.urlopen('" + url + "') as response:\r\n" +
                "    print(response.status)\r\n",
        };

        private protected async Task<JobRun> RunAsync(
            CodeLanguage language,
            string program,
            Action<IDictionary<string, string>> environment = null,
            string host = null)
        {
            Output.WriteLine(language + ": " + (host ?? CodeRuntimes.Describe(language)));
            JobRun run = await CodeRuntimes.RunAsync(language, program, Folder, environment, host, Output.WriteLine);
            Output.WriteLine(run.ToString());
            return run;
        }

        private protected async Task TheControlReachesOnlyTheTrapAsync(
            CodeLanguage language, ProxyTrap trap, string url)
        {
            string control = Path.Join(Folder, "control", "control" + CodeExports.Extension(language));
            Directory.CreateDirectory(Path.GetDirectoryName(control));
            File.WriteAllText(control, DefaultClient(language, url), new UTF8Encoding(false));

            JobRun run = await RunAsync(language, control, trap.Proxies);

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Contains("200", run.Output, StringComparison.Ordinal);
            Assert.Equal(new[] { "GET " + url + " HTTP/1.1" }, trap.RequestLines);
            Assert.Equal(1, trap.Connections);
        }

        private protected async Task SendsWhatXmatSendsAsync(CodeLanguage language, string name)
        {
            (bool ipv6, ReplayHttpVersion version, Func<string, RequestReplayDraft> make) = ReplayWireCases.Case(name);
            using var server = new RawLoopback(ipv6, "xmat-ok");
            RequestReplayDraft draft = make(server.Origin);
            ReceivedRequest xmat = await SentByXmatAsync(server, draft, version);
            bool bodyFile = draft.GetBodyLength() > RequestCodeExportOperation.MaxInlineBodyBytes;
            CodeExport export = await CodeExports.PrepareAsync(draft, language, version, inline: !bodyFile);
            string program = CodeExports.WriteProgram(Folder, name, export, bodyFile);

            Task<ReceivedRequest> received = server.AcceptAsync(timeoutSeconds: 300);
            JobRun run = await RunAsync(language, program);
            ReceivedRequest code = await received;

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Contains("200", run.Output, StringComparison.Ordinal);
            if (name != "head")
            {
                Assert.Contains("xmat-ok", run.Output, StringComparison.Ordinal);
            }

            Assert.Equal(xmat.Lines, code.Lines);
            Assert.Equal(xmat.Body, code.Body);
        }

        private protected async Task HostileTextArrivesUnchangedAsync(CodeLanguage language)
        {
            using var server = new RawLoopback();
            string url = server.Origin + "/it's/$(x)/q?a='b'&c=$(d)&e=`f`";
            string headers = "X-Hostile: " + Hostile + "\r\n" + HostileName + ": $(v)\r\nX-Tail: ends\\\\";
            RequestReplayDraft draft = Draft(Method, url, headers, Hostile);
            ReceivedRequest xmat = await SentByXmatAsync(server, draft, ReplayHttpVersion.Auto);
            CodeExport export = await CodeExports.PrepareAsync(draft, language);
            string program = CodeExports.WriteProgram(Folder, "hostile", export, bodyFile: false);

            Task<ReceivedRequest> received = server.AcceptAsync(timeoutSeconds: 300);
            JobRun run = await RunAsync(language, program);
            ReceivedRequest code = await received;

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Equal(xmat.Lines, code.Lines);
            Assert.Equal(xmat.Body, code.Body);
            Assert.StartsWith(Method + " ", code.Lines[0], StringComparison.Ordinal);
            Assert.Equal(Encoding.ASCII.GetBytes(Hostile), code.FieldValueBytes("X-Hostile"));
            Assert.Equal("$(v)"u8.ToArray(), code.FieldValueBytes(HostileName));
            Assert.Equal(Encoding.UTF8.GetBytes(Hostile), code.Body);
        }

        private protected async Task ABodyFileThatChangedSendsNothingAsync(CodeLanguage language)
        {
            using var server = new RawLoopback();
            RequestReplayDraft draft = Draft(
                "PUT", server.Origin + "/b", "Content-Type: application/octet-stream", bytes: [1, 2, 3, 4]);
            CodeExport export = await CodeExports.PrepareAsync(draft, language, inline: false);
            string program = CodeExports.WriteProgram(Folder, "changed", export, bodyFile: true);
            string body = Path.Join(Folder, "changed", "bodies", "00001.bin");

            foreach (byte[] changed in new byte[][] { [1, 2, 3, 5], [1, 2, 3], [1, 2, 3, 4, 0] })
            {
                File.WriteAllBytes(body, changed);
                JobRun run = await RunAsync(language, program);

                Assert.NotEqual(0, run.ExitCode);
                Assert.False(server.HasPendingConnection);
            }

            File.Delete(body);
            JobRun missing = await RunAsync(language, program);

            Assert.NotEqual(0, missing.ExitCode);
            Assert.False(server.HasPendingConnection);
        }

        private protected async Task TheCheckedBytesAreSentAsync(CodeLanguage language)
        {
            using var server = new HookedLoopback();
            byte[] body = Enumerable.Range(0, 1024 * 1024).Select(index => (byte)(index * 7)).ToArray();
            RequestReplayDraft draft = Draft(
                "PUT", server.Origin + "/checked", "Content-Type: application/octet-stream", bytes: body);
            CodeExport export = await CodeExports.PrepareAsync(draft, language, inline: false);
            string program = CodeExports.WriteProgram(Folder, "checked", export, bodyFile: true);
            string file = Path.Join(Folder, "checked", "bodies", "00001.bin");

            Task<byte[]> received = server.AcceptBodyAsync(() => File.WriteAllBytes(file, new byte[body.Length]));
            JobRun run = await RunAsync(language, program);

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Equal(body, await received);
            Assert.Equal(new byte[body.Length], File.ReadAllBytes(file));
        }

        private protected async Task TheEnvironmentsProxiesChangeNothingAsync(CodeLanguage language)
        {
            using var server = new RawLoopback();
            using var trap = new ProxyTrap();
            string url = server.Origin + "/direct";

            await TheControlReachesOnlyTheTrapAsync(language, trap, url);

            Assert.False(server.HasPendingConnection);

            CodeExport export = await CodeExports.PrepareAsync(Draft("GET", url, "X-A: 1"), language);
            string program = CodeExports.WriteProgram(Folder, "proxy", export, bodyFile: false);
            Task<ReceivedRequest> received = server.AcceptAsync(timeoutSeconds: 300);
            JobRun run = await RunAsync(language, program, trap.Proxies);
            ReceivedRequest request = await received;

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Equal("GET /direct HTTP/1.1", request.Lines[0]);
            Assert.Equal(1, trap.Connections);
        }

        private protected async Task AnUntrustedServerGetsNoRequestAsync(CodeLanguage language)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var server = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("xmat-ok"), new LoopbackTls(certificate));
            string root = Path.Join(Folder, "root.pem");
            string keys = Path.Join(Folder, "keys.log");
            File.WriteAllText(root, authority.Root.ExportCertificatePem());
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("GET", server.Origin + "/secure", "X-A: 1"), language, ReplayHttpVersion.Http11);
            string program = CodeExports.WriteProgram(Folder, "untrusted", export, bodyFile: false);

            JobRun run = await RunAsync(language, program, environment =>
            {
                environment["SSL_CERT_FILE"] = root;
                environment["SSL_CERT_DIR"] = Folder;
                environment["REQUESTS_CA_BUNDLE"] = root;
                environment["CURL_CA_BUNDLE"] = root;
                environment["SSLKEYLOGFILE"] = keys;
            });

            Assert.NotEqual(0, run.ExitCode);
            Assert.True(server.Connections >= 1, "The code never connected.");
            Assert.Empty(server.Requests);
            Assert.False(File.Exists(keys));
        }

        private protected async Task AServerOfAnotherNameGetsNoRequestAsync(CodeLanguage language)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.IssueServer("other.test", ["other.test"]);
            await using var server = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("xmat-ok"), new LoopbackTls(certificate));
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("GET", server.Origin + "/name", "X-A: 1"), language, ReplayHttpVersion.Http11);
            string program = CodeExports.WriteProgram(
                Folder, "another-name", export, bodyFile: false, CodeExports.Trusting(authority));

            JobRun run = await RunAsync(language, program);

            Assert.NotEqual(0, run.ExitCode);
            Assert.True(server.Connections >= 1, "The code never connected.");
            Assert.Empty(server.Requests);
        }

        private protected async Task TrustedHttpsArrivesAsync(CodeLanguage language)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            using var trap = new ProxyTrap();
            await using var server = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("xmat-ok"), new LoopbackTls(certificate));
            RequestReplayDraft draft = Draft(
                "POST", server.Origin + "/secure?q=1", "X-First: 1\r\nContent-Type: text/plain\r\nX-A: two", "body");
            using (var sender = new ReplaySender(new ReplaySenderSetup(ChainPolicyFactory: authority.Policy)))
            {
                _ = await sender.SendAsync(draft, Options(ReplayHttpVersion.Http11), CancellationToken.None);
            }

            CodeExport export = await CodeExports.PrepareAsync(draft, language, ReplayHttpVersion.Http11);
            string program = CodeExports.WriteProgram(
                Folder, "trusted", export, bodyFile: false, CodeExports.Trusting(authority));

            JobRun run = await RunAsync(language, program, environment => environment["HTTPS_PROXY"] = trap.Origin);

            Assert.True(run.ExitCode == 0, run.ToString());
            Assert.Contains("xmat-ok", run.Output, StringComparison.Ordinal);
            Assert.Equal(2, server.Requests.Count);
            LoopbackRequest xmat = server.Requests[0];
            LoopbackRequest code = server.Requests[1];
            Assert.Equal((xmat.Method, xmat.Target, xmat.Version), (code.Method, code.Target, code.Version));
            Assert.Equal(xmat.Headers, code.Headers);
            Assert.Equal(xmat.Body, code.Body);
            Assert.Equal(0, trap.Connections);
        }

        private protected async Task Http2ArrivesAsync(CodeLanguage language, string version)
        {
            Assert.True(ReplayTransportOptions.TryParseVersion(version, out ReplayHttpVersion parsed));
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            var protocols = new ConcurrentQueue<string>();
            LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                async context =>
                {
                    protocols.Enqueue(context.Request.Protocol);
                    await context.Response.WriteAsync("xmat-ok");
                },
                useTls: true,
                certificate: certificate);
            try
            {
                RequestReplayDraft draft = Draft(
                    "PUT",
                    origin.Url("/two?q=1"),
                    "X-First: 1\r\nX-A: one\r\nContent-Type: text/plain\r\nX-A: two",
                    "body");
                using (var sender = new ReplaySender(new ReplaySenderSetup(ChainPolicyFactory: authority.Policy)))
                {
                    _ = await sender.SendAsync(draft, Options(parsed), CancellationToken.None);
                }

                CodeExport export = await CodeExports.PrepareAsync(draft, language, parsed);
                string program = CodeExports.WriteProgram(
                    Folder, "http2-" + version, export, bodyFile: false, CodeExports.Trusting(authority));

                JobRun run = await RunAsync(language, program);

                Assert.True(run.ExitCode == 0, run.ToString());
                Assert.Equal(new[] { "HTTP/2", "HTTP/2" }, protocols);
                ObservedRequest[] requests = origin.Requests.ToArray();
                Assert.Equal(2, requests.Length);
                Assert.Equal((requests[0].Method, requests[0].Path), (requests[1].Method, requests[1].Path));
                Assert.Equal(KestrelFieldsByName(requests[0]), KestrelFieldsByName(requests[1]));
                Assert.Matches("^one, ?two$", requests[1].Headers["X-A"]);
                Assert.Equal(requests[0].Body, requests[1].Body);
            }
            finally
            {
                await origin.DisposeAsync();
            }
        }

        private protected async Task ExactHttp2NeverDowngradesAsync(CodeLanguage language)
        {
            using var authority = new TestCertificateAuthority();
            using X509Certificate2 certificate = authority.Issue(address: IPAddress.Loopback);
            await using var server = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("xmat-ok"), new LoopbackTls(certificate));
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("GET", server.Origin + "/two", "X-A: 1"), language, ReplayHttpVersion.Http2);
            string program = CodeExports.WriteProgram(
                Folder, "no-downgrade", export, bodyFile: false, CodeExports.Trusting(authority));

            JobRun run = await RunAsync(language, program);

            Assert.NotEqual(0, run.ExitCode);
            Assert.True(server.Connections >= 1, "The code never connected.");
            Assert.Empty(server.Requests);
        }

        private static ReplaySendOptions Options(ReplayHttpVersion version) =>
            new(TimeSpan.FromSeconds(30), ReplaySendOptions.DefaultMaxResponseBytes, 0, version);

        private static IEnumerable<KeyValuePair<string, string>> KestrelFieldsByName(ObservedRequest request) =>
            request.Headers.OrderBy(header => header.Key, StringComparer.OrdinalIgnoreCase);

        private protected static async Task<ReceivedRequest> SentByXmatAsync(
            RawLoopback server, RequestReplayDraft draft, ReplayHttpVersion version)
        {
            Task<ReceivedRequest> sent = server.AcceptAsync();
            using (var sender = new ReplaySender())
            {
                _ = await sender.SendAsync(draft, Options(version), CancellationToken.None);
            }

            return await sent;
        }
    }
}
