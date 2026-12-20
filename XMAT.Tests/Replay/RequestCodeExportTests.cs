// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;

namespace XMAT.Tests.Replay
{
    public sealed class RequestCodeExportTests
    {
        private const string Url = "http://127.0.0.1:9/items/7?page=2";

        private static readonly string[] Metadata = ["cr", "lf", "nul", "lone-surrogate", "non-bmp"];

        private static readonly string[] Tokens = ["backtick", "dollar", "single-quote", "pipe"];

        public static TheoryData<string> LanguageNames => new("powershell", "csharp", "python");

        public static TheoryData<string, string, string, string> Refusals => new()
        {
            { "incomplete", "powershell", RequestFileCodes.RequestIncomplete, null },
            { "incomplete-and-scoped", "python", RequestFileCodes.RequestIncomplete, null },
            { "scoped-ipv6", "csharp", ReplayDestination.ScopedIpv6Code, null },
            { "inline-too-large", "python", CodeExportCodes.BodyTooLarge, null },
            { "inline-too-large-and-proxy", "powershell", CodeExportCodes.BodyTooLarge, "Proxy" },
            { "file-too-large", "csharp", CodeExportCodes.BodyTooLarge, null },
            { "control-header", "python", ReplayControlHeaders.Code, null },
            { "control-header-and-proxy", "csharp", ReplayControlHeaders.Code, "Proxy" },
            { "non-ascii-header", "powershell", ReplayOperation.RequestInvalidCode, null },
            { "http2-cleartext", "csharp", ReplayOperation.Http2HttpsCode, null },
            { "http2-cleartext", "python", ReplayOperation.Http2HttpsCode, "Http2Exact" },
            { "connect-to", "powershell", CodeExportCodes.Unsupported, "ConnectTo" },
            { "proxy", "csharp", CodeExportCodes.Unsupported, "Proxy" },
            { "client-certificate", "python", CodeExportCodes.Unsupported, "ClientCertificate" },
            { "windows-auth", "powershell", CodeExportCodes.Unsupported, "WindowsAuth" },
            { "redirects", "csharp", CodeExportCodes.Unsupported, "Redirects" },
            { "numbered-url", "python", CodeExportCodes.Unsupported, "NumberedUrl" },
            { "http2-exact", "python", CodeExportCodes.Unsupported, "Http2Exact" },
            { "auto-https", "python", CodeExportCodes.Unsupported, "Http2Negotiated" },
            { "proxy-and-head-body", "powershell", CodeExportCodes.Unsupported, "Proxy" },
            { "head-body", "csharp", CodeExportCodes.HeadBody, null },
        };

        public static TheoryData<string, string> HostileText
        {
            get
            {
                var data = new TheoryData<string, string>();
                string[] positions = ["method", "header-name", "header-value", "url-path", "url-query", "body-text"];
                foreach (string position in positions)
                {
                    foreach (string kind in Metadata.Concat(Tokens).Concat(["quote", "paren"]))
                    {
                        data.Add(position, kind);
                    }
                }

                return data;
            }
        }

        [Theory]
        [InlineData("powershell", ".ps1", "PowerShell", "7.4", true)]
        [InlineData("csharp", ".cs", ".NET SDK", "10.0", true)]
        [InlineData("python", ".py", "Python", "3.10", false)]
        public void EachLanguage_DeclaresItsRuntime_AndTheHttpVersionsThatItSendsAsXmatDoes(
            string name, string extension, string runtime, string version, bool http2)
        {
            CodeLanguage language = CodeExports.Language(name);
            CodeLanguageFeatures features = RequestCodeExportOperation.Features(language);

            Assert.Equal(
                (language, name, extension, runtime, version, http2),
                (features.Language, features.Name, features.Extension, features.Runtime, features.MinimumVersion,
                    features.NegotiatesHttp2));
            ReplayHttpVersion[] versions = http2
                ? [ReplayHttpVersion.Auto, ReplayHttpVersion.Http11, ReplayHttpVersion.Http2]
                : [ReplayHttpVersion.Auto, ReplayHttpVersion.Http11];
            Assert.Equal(versions, features.HttpVersions);
            Assert.True(RequestCodeExportOperation.TryParse(name, out CodeLanguage parsed));
            Assert.Equal(language, parsed);
        }

        [Theory]
        [InlineData("PowerShell")]
        [InlineData("pwsh")]
        [InlineData("c#")]
        [InlineData("cs")]
        [InlineData("py")]
        [InlineData(" python")]
        [InlineData("")]
        [InlineData(null)]
        public void TryParse_TakesOnlyTheLanguageNames(string name) =>
            Assert.False(RequestCodeExportOperation.TryParse(name, out _));

        [Fact]
        public async Task Execute_FreezesTheRequestAsXmatSendsIt_InARepresentationThatOwnsItsBody()
        {
            byte[] body = [0, 13, 10, 255, 34, 39];
            byte[] original = body.ToArray();
            var draft = new RequestReplayDraft
            {
                Method = "patch",
                Url = Url,
                HeadersText = "X-First: 1\r\nContent-Type: text/plain\r\nX-A: one\r\nX-A: two\r\n" +
                    "Content-Language: en\r\nHost: ignored.test\r\nContent-Length: 99\r\nConnection: close",
            };
            draft.SetBodyBytes(body);

            CodeExport export = await CodeExports.PrepareAsync(draft, CodeLanguage.Python);
            draft.HeadersText = "X-Changed: 1";
            draft.Url = "http://127.0.0.1:9/changed";
            body[0] = 99;

            Assert.Equal(
                (CodeLanguage.Python, "PATCH", Url, false, "127.0.0.1", 9, "/items/7?page=2", "127.0.0.1:9"),
                (export.Language, export.Method, export.Url, export.Secure, export.Host, export.Port, export.Target,
                    export.Authority));
            Assert.Equal(ReplayHttpVersion.Auto, export.HttpVersion);
            Assert.Equal(
                new[] { ("X-First", "1"), ("X-A", "one, two") },
                export.RequestHeaders.Select(header => (header.Name, header.Value)));
            Assert.Equal(
                new[] { ("Content-Type", "text/plain"), ("Content-Language", "en") },
                export.ContentHeaders.Select(header => (header.Name, header.Value)));
            Assert.Equal(original, export.Body.ToArray());
            Assert.False(MemoryMarshal.TryGetArray(export.Body, out ArraySegment<byte> held) && held.Array == body);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(original)), export.BodySha256);
        }

        [Theory]
        [InlineData("http://[::1]:8080/six?x=1", false, "::1", 8080, "/six?x=1", "[::1]:8080")]
        [InlineData("http://127.0.0.1/", false, "127.0.0.1", 80, "/", "127.0.0.1")]
        [InlineData("https://127.0.0.1/p", true, "127.0.0.1", 443, "/p", "127.0.0.1")]
        [InlineData("https://127.0.0.1:80/p", true, "127.0.0.1", 80, "/p", "127.0.0.1:80")]
        public async Task Execute_ConnectsAndNamesTheHostAsXmatsSenderDoes(
            string url, bool secure, string host, int port, string target, string authority)
        {
            CodeExport export = await CodeExports.PrepareAsync(Draft("GET", url, "X-A: 1"), CodeLanguage.CSharp);

            Assert.Equal(
                (url, secure, host, port, target, authority),
                (export.Url, export.Secure, export.Host, export.Port, export.Target, export.Authority));
        }

        [Theory]
        [MemberData(nameof(Refusals))]
        public async Task Execute_RefusesWhatTheCodeWouldNotSendAsXmatDoes(
            string name, string language, string code, string reason)
        {
            CodeExportRequest request = Refused(name, CodeExports.Language(language));

            OperationResult<CodeExport> result = await CodeExports.ExecuteAsync(request);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(code, Assert.Single(result.Diagnostics).Code);
            Assert.Null(result.Value);
            Assert.Equal(reason, RequestCodeExportOperation.Unsupported(request)?.ToString());
        }

        [Fact]
        public async Task AManagedRoute_IsRefused_ForEveryLanguage()
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            var route = new ManagedReplayRouteState(
                Guid.NewGuid(),
                Guid.NewGuid(),
                proxy,
                (_, _, _) => throw new InvalidOperationException("An export opened a managed connection."));
            using ManagedReplayRouteLease lease = route.Acquire();
            foreach (CodeLanguage language in RequestCodeExportOperation.Languages)
            {
                var request = new CodeExportRequest(
                    Draft("GET", Url, "X-A: 1"), new ReplayTransportOptions(ManagedRoute: lease), 0, language);

                OperationResult<CodeExport> result = await CodeExports.ExecuteAsync(request);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(CodeExportCodes.Unsupported, Assert.Single(result.Diagnostics).Code);
                Assert.Equal(CodeUnsupported.ManagedRoute, RequestCodeExportOperation.Unsupported(request));
            }
        }

        [Theory]
        [InlineData("powershell", "https://127.0.0.1:9/x", "2")]
        [InlineData("csharp", "https://127.0.0.1:9/x", "auto")]
        [InlineData("python", "https://127.0.0.1:9/x", "1.1")]
        [InlineData("python", "http://127.0.0.1:9/x", "auto")]
        public async Task Execute_TakesEveryVersionThatTheLanguageSendsAsXmatDoes(
            string language, string url, string version)
        {
            Assert.True(ReplayTransportOptions.TryParseVersion(version, out ReplayHttpVersion parsed));
            CodeExportRequest request =
                CodeExports.Request(Draft("GET", url, "X-A: 1"), CodeExports.Language(language), parsed);

            OperationResult<CodeExport> result = await CodeExports.ExecuteAsync(request);

            Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(diagnostic => diagnostic.Code)));
            Assert.Equal(parsed, result.Value.HttpVersion);
            Assert.Null(RequestCodeExportOperation.Unsupported(request));
        }

        [Theory]
        [InlineData(64 * 1024, true, true)]
        [InlineData(64 * 1024 + 1, true, false)]
        [InlineData(64 * 1024 + 1, false, true)]
        [InlineData(64 * 1024 * 1024, false, true)]
        [InlineData(64 * 1024 * 1024 + 1, false, false)]
        public async Task ABody_IsHeldTo64KiBInTheCode_AndTo64MiBInABodyFile(int length, bool inline, bool prepared)
        {
            RequestReplayDraft draft =
                Draft("POST", Url, "Content-Type: application/octet-stream", bytes: new byte[length]);

            OperationResult<CodeExport> result =
                await CodeExports.ExecuteAsync(CodeExports.Request(draft, CodeLanguage.PowerShell, inline: inline));

            Assert.Equal(prepared, result.Succeeded);
            if (prepared)
            {
                Assert.Equal(length, result.Value.Body.Length);
            }
            else
            {
                Assert.Equal(CodeExportCodes.BodyTooLarge, Assert.Single(result.Diagnostics).Code);
            }
        }

        [Fact]
        public async Task Execute_ThatIsCancelled_PreparesNothing()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            OperationResult<CodeExport> result = await CodeExports.ExecuteAsync(
                CodeExports.Request(Draft("GET", Url, "X-A: 1"), CodeLanguage.Python), cancellation.Token);

            Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
            Assert.Null(result.Value);
        }

        [Theory]
        [MemberData(nameof(HostileText))]
        public async Task HostileText_IsRefusedAsInvalidMetadata_OrExportedAsXmatWouldSendIt(
            string position, string kind)
        {
            string hostile = "a" + Hostile(kind) + "b";
            RequestReplayDraft draft = position switch
            {
                "method" => Draft(hostile, Url, "X-A: 1"),
                "header-name" => Draft("GET", Url, "X-" + hostile + ": 1"),
                "header-value" => Draft("GET", Url, "X-A: " + hostile),
                "url-path" => Draft("GET", "http://127.0.0.1:9/" + hostile, "X-A: 1"),
                "url-query" => Draft("GET", "http://127.0.0.1:9/p?q=" + hostile, "X-A: 1"),
                _ => Draft("POST", Url, "Content-Type: text/plain", hostile),
            };
            bool? refused = position switch
            {
                "method" or "header-name" => !Tokens.Contains(kind),
                "header-value" => Metadata.Contains(kind),
                "body-text" => kind == "lone-surrogate",
                _ => null,
            };
            using HttpRequestMessage sent = SentByXmat(draft);
            Assert.Equal(refused ?? sent == null, sent == null);

            foreach (CodeLanguage language in RequestCodeExportOperation.Languages)
            {
                OperationResult<CodeExport> result =
                    await CodeExports.ExecuteAsync(CodeExports.Request(draft, language));

                if (sent == null)
                {
                    Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                    Assert.Equal(ReplayOperation.RequestInvalidCode, Assert.Single(result.Diagnostics).Code);
                    Assert.Null(result.Value);
                    continue;
                }

                CodeExport export = result.Value;
                string code = CodeExports.Text(export);
                (string Name, string Value)[] headers =
                    export.RequestHeaders.Select(header => (header.Name, header.Value)).ToArray();
                switch (position)
                {
                    case "method":
                        Assert.Equal(sent.Method.Method, export.Method);
                        Assert.Contains(CodeExports.Literal(language, export.Method), code, StringComparison.Ordinal);
                        break;
                    case "header-name":
                        Assert.Contains(("X-" + hostile, "1"), headers);
                        Assert.Contains(CodeExports.Literal(language, "X-" + hostile), code, StringComparison.Ordinal);
                        break;
                    case "header-value":
                        Assert.Contains(("X-A", hostile), headers);
                        Assert.Contains(CodeExports.Literal(language, hostile), code, StringComparison.Ordinal);
                        break;
                    case "body-text":
                        byte[] utf8 = Encoding.UTF8.GetBytes(hostile);
                        Assert.Equal(utf8, export.Body.ToArray());
                        Assert.Contains(Convert.ToBase64String(utf8), code, StringComparison.Ordinal);
                        break;
                    default:
                        Assert.Equal(sent.RequestUri.AbsoluteUri, export.Url);
                        Assert.Contains(CodeExports.Literal(language, export.Url), code, StringComparison.Ordinal);
                        break;
                }
            }
        }

        [Theory]
        [InlineData("powershell", "", "''")]
        [InlineData("powershell", "a'b", "'a''b'")]
        [InlineData("powershell", "\u2018x\u2019\u201a\u201b", "'\u2018\u2018x\u2019\u2019\u201a\u201a\u201b\u201b'")]
        [InlineData("powershell", "$(Get-Date) ${env:PATH} `n \" \\", "'$(Get-Date) ${env:PATH} `n \" \\'")]
        [InlineData("csharp", "", "\"\"")]
        [InlineData("csharp", "a\"b\\c{0}'", "\"a\\\"b\\\\c{0}'\"")]
        [InlineData("csharp", "caf\u00e9\t\u2028\u202e\u007f", "\"caf\\u00e9\\u0009\\u2028\\u202e\\u007f\"")]
        [InlineData("csharp", "\\u0022", "\"\\\\u0022\"")]
        [InlineData("python", "", "''")]
        [InlineData("python", "a'b\\c\"", "'a\\'b\\\\c\"'")]
        [InlineData("python", "caf\u00e9\t\u2028\u202e\u007f", "'caf\\xe9\\x09\\u2028\\u202e\\x7f'")]
        [InlineData("python", "\\N{BULLET} \\x41", "'\\\\N{BULLET} \\\\x41'")]
        public void Literal_EscapesWhatTheLanguageWouldRead(string language, string value, string literal) =>
            Assert.Equal(literal, CodeExports.Literal(CodeExports.Language(language), value));

        [Fact]
        public void Literal_EscapesACharacterBeyondTheBmpAsTheLanguageSpellsIt()
        {
            string face = char.ConvertFromUtf32(0x1F600);

            Assert.Equal("'" + face + "'", PowerShellCodeRenderer.Literal(face));
            Assert.Equal("\"\\ud83d\\ude00\"", CSharpCodeRenderer.Literal(face));
            Assert.Equal("'\\U0001f600'", PythonCodeRenderer.Literal(face));
        }

        [Theory]
        [MemberData(nameof(LanguageNames))]
        public async Task Code_HoldsTheRequestOnlyAsLiteralsAndBase64_AndNoWayAroundXmatsTransport(string name)
        {
            CodeLanguage language = CodeExports.Language(name);
            const string Hostile =
                "q' \" \\ $(x) `n {0} %PATH% \\u0041 ''); exit 7; #\"); System.Environment.Exit(7); //";
            byte[] body = Encoding.UTF8.GetBytes("canary-body");
            var draft = Draft(
                "PO'`$T|!", "http://b\u00fccher.test:9/it's/$(x)?a=`b`&c='d'",
                "X-Hostile: " + Hostile + "\r\nContent-Type: text/plain", bytes: body);
            CodeExport export = await CodeExports.PrepareAsync(draft, language);

            byte[] bytes = CodeExports.Render(export);
            string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');

            Assert.Contains(CodeExports.Literal(language, Hostile), text, StringComparison.Ordinal);
            Assert.Contains(CodeExports.Literal(language, "PO'`$T|!"), text, StringComparison.Ordinal);
            Assert.Contains(Convert.ToBase64String(body), text, StringComparison.Ordinal);
            Assert.DoesNotContain("canary-body", text, StringComparison.Ordinal);
            foreach (string forbidden in new[]
            {
                "curl", "Invoke-WebRequest", "Invoke-RestMethod", "SkipCertificateCheck",
                "ServerCertificateCustomValidationCallback", "DangerousAcceptAnyServerCertificateValidator",
                "RemoteCertificateValidationCallback", "_create_unverified_context", "CERT_NONE",
                "check_hostname = False", "UseDefaultCredentials", "DefaultNetworkCredentials", "DefaultCredentials",
                "import requests", "urllib.request", "getproxies", "GetSystemWebProxy", "DefaultProxy",
                "set_default_verify_paths", "load_default_certs", "create_default_context", "keylog_filename",
                "BEGIN CERTIFICATE", "CustomRootTrust", "CustomTrustStore", "X509ChainPolicy",
                "CertificateChainPolicy", "TrustMode",
            })
            {
                Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
            }

            string unpaired = text.Replace("\r\n", string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", unpaired, StringComparison.Ordinal);
            if (language == CodeLanguage.PowerShell)
            {
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
                Assert.StartsWith("#Requires -Version 7.4\r\n", text, StringComparison.Ordinal);
            }
            else
            {
                Assert.All(bytes, value => Assert.True(value < 0x80, $"0x{value:X2} is not ASCII."));
            }
        }

        [Fact]
        public async Task PythonCode_TrustsOnlyTheWindowsRootStore_AndChecksTheServersName()
        {
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("GET", "https://127.0.0.1:9/x", "X-A: 1"), CodeLanguage.Python, ReplayHttpVersion.Http11);

            string text = CodeExports.Text(export);

            foreach (string required in new[]
            {
                "PROTOCOL_TLS_CLIENT", "CERT_REQUIRED", "check_hostname = True", "enum_certificates('ROOT')",
                "1.3.6.1.5.5.7.3.1", "VERIFY_X509_PARTIAL_CHAIN",
            })
            {
                Assert.Contains(required, text, StringComparison.Ordinal);
            }

            foreach (string forbidden in new[]
            {
                "enum_certificates('CA')", "enum_certificates(\"CA\")", "SSL_CERT_FILE", "SSL_CERT_DIR",
                "SSLKEYLOGFILE", "cafile", "capath",
            })
            {
                Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
            }
        }

        [Theory]
        [MemberData(nameof(LanguageNames))]
        public async Task Code_TrustsATestsRoot_OnlyWhenItsHooksNameIt(string name)
        {
            using var authority = new TestCertificateAuthority();
            string firstLine = Convert.ToBase64String(authority.Root.RawData)[..64];
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("GET", "https://127.0.0.1:9/x", "X-A: 1"), CodeExports.Language(name), ReplayHttpVersion.Http11);

            string production = CodeExports.Text(export);
            string tested = CodeExports.Text(export, hooks: CodeExports.Trusting(authority));

            Assert.DoesNotContain(firstLine, production, StringComparison.Ordinal);
            Assert.Contains(firstLine, tested, StringComparison.Ordinal);
        }

        [Theory]
        [MemberData(nameof(LanguageNames))]
        public async Task Code_TheTestHooks_ChangeOnlyItsTrustInputs(string name)
        {
            CodeLanguage language = CodeExports.Language(name);
            using var authority = new TestCertificateAuthority();
            string firstLine = Convert.ToBase64String(authority.Root.RawData)[..64];
            byte[] body = Encoding.UTF8.GetBytes("hooked-body");
            const string Hooked = "https://127.0.0.1:9/hooked?q=1";
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("HOOKED", Hooked, "X-Hooked: hooked-value", bytes: body), language, ReplayHttpVersion.Http11);

            string[] production = CodeExports.Text(export).Split("\r\n");
            string[] tested = CodeExports.Text(export, hooks: CodeExports.Trusting(authority)).Split("\r\n");
            int prefix = production.Zip(tested).TakeWhile(pair => pair.First == pair.Second).Count();
            int suffix = Enumerable.Reverse(production)
                .Zip(Enumerable.Reverse(tested))
                .Take(Math.Min(production.Length, tested.Length) - prefix)
                .TakeWhile(pair => pair.First == pair.Second)
                .Count();
            string removed = string.Join("\n", production[prefix..^suffix]);
            string added = string.Join("\n", tested[prefix..^suffix]);
            string kept = string.Join("\n", production[..prefix].Concat(production[^suffix..]));

            Assert.Contains(firstLine, added, StringComparison.Ordinal);
            foreach (string request in new[]
            {
                CodeExports.Literal(language, Hooked), CodeExports.Literal(language, "HOOKED"),
                CodeExports.Literal(language, "X-Hooked"), CodeExports.Literal(language, "hooked-value"),
                Convert.ToBase64String(body),
            })
            {
                Assert.Contains(request, kept, StringComparison.Ordinal);
                Assert.DoesNotContain(request, removed + "\n" + added, StringComparison.Ordinal);
            }

            if (language == CodeLanguage.Python)
            {
                Assert.Contains("enum_certificates('ROOT')", removed, StringComparison.Ordinal);
                Assert.DoesNotContain("check_hostname", removed + "\n" + added, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("CustomRootTrust", added, StringComparison.Ordinal);
            }

            foreach (string forbidden in new[]
            {
                "check_hostname = False", "CERT_NONE", "VERIFY_X509_PARTIAL_CHAIN", "ServerCertificateCustomValidation",
                "RemoteCertificateValidationCallback", "SkipCertificateCheck",
            })
            {
                Assert.DoesNotContain(forbidden, added, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Theory]
        [MemberData(nameof(LanguageNames))]
        public async Task Code_WithABodyFile_ChecksItsLengthAndHash_AndHoldsNoneOfIt(string name)
        {
            CodeLanguage language = CodeExports.Language(name);
            byte[] body = Enumerable.Range(0, 300).Select(index => (byte)index).ToArray();
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("PUT", Url, "Content-Type: application/octet-stream", bytes: body), language, inline: false);

            string text = CodeExports.Text(export, new CodeBodyFile(1));

            Assert.Contains(CodeExports.Literal(language, "../bodies/00001.bin"), text, StringComparison.Ordinal);
            Assert.Contains(export.BodySha256, text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("300", text, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(body)[..32], text, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("empty")]
        [InlineData("text")]
        [InlineData("binary")]
        [InlineData("line-break")]
        public async Task PowerShellCode_ExitsOnlyWhereASavedBodyFileFailsItsCheck(string kind)
        {
            RequestReplayDraft draft = kind switch
            {
                "empty" => Draft("POST", Url, string.Empty),
                "text" => Draft("POST", Url, "Content-Type: text/plain", "plain text"),
                "binary" => Draft("PUT", Url, "Content-Type: application/octet-stream", bytes: [0, 13, 10, 39, 255]),
                _ => Draft("POST", Url, "Content-Type: text/plain", "first\r\nsecond\nthird"),
            };
            CodeExport copied = await CodeExports.PrepareAsync(draft, CodeLanguage.PowerShell);
            CodeExport saved = await CodeExports.PrepareAsync(draft, CodeLanguage.PowerShell, inline: false);
            CodeBodyFile bodyFile = saved.Body.IsEmpty ? null : new CodeBodyFile(1);
            string[] savedLines = CodeExports.Text(saved, bodyFile).Split("\r\n");
            int[] exits = Enumerable.Range(0, savedLines.Length).Where(index => Exits(savedLines[index])).ToArray();
            string[] bodyFileChecks = bodyFile == null
                ? []
                : [
                    "if ($bodyFile.Length -ne " + saved.Body.Length + ") {",
                    "if ($sha256 -cne " + PowerShellCodeRenderer.Literal(saved.BodySha256) + ") {",
                ];

            Assert.DoesNotContain(CodeExports.Text(copied).Split("\r\n"), Exits);
            Assert.All(exits, index => Assert.Equal("exit 2", savedLines[index].Trim()));
            Assert.Equal(bodyFileChecks, exits.Select(index => savedLines[index - 2].Trim()));
        }

        [Theory]
        [InlineData(1, "../bodies/00001.bin")]
        [InlineData(42, "../bodies/00042.bin")]
        [InlineData(99_999, "../bodies/99999.bin")]
        public void ABodyFile_IsNamedByItsOrdinal(int ordinal, string path)
        {
            var file = new CodeBodyFile(ordinal);

            Assert.Equal((ordinal, path), (file.Ordinal, file.RelativePath));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(100_000)]
        [InlineData(int.MaxValue)]
        public void ABodyFile_HasAnOrdinalOfOneToFiveDigits(int ordinal) =>
            Assert.Throws<ArgumentOutOfRangeException>(() => new CodeBodyFile(ordinal));

        [Fact]
        public void NoBodyFileName_CanBeSupplied()
        {
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                BindingFlags.Static | BindingFlags.DeclaredOnly;

            ConstructorInfo constructor = Assert.Single(typeof(CodeBodyFile).GetConstructors(All));
            Assert.Equal(
                new[] { typeof(int) }, constructor.GetParameters().Select(parameter => parameter.ParameterType));
            Assert.DoesNotContain(typeof(CodeBodyFile).GetProperties(All), property => property.CanWrite);
            Assert.All(
                typeof(RequestCodeRenderer).GetMethods(All).Where(method => !method.IsPrivate),
                method => Assert.DoesNotContain(
                    method.GetParameters(), parameter => parameter.ParameterType == typeof(string)));
        }

        [Fact]
        public async Task Write_RefusesABodyFileForAnEmptyBody_AndAnInlineBodyOver64KiB()
        {
            byte[] over = new byte[RequestCodeExportOperation.MaxInlineBodyBytes + 1];
            foreach (CodeLanguage language in RequestCodeExportOperation.Languages)
            {
                CodeExport empty =
                    await CodeExports.PrepareAsync(Draft("POST", Url, string.Empty), language, inline: false);
                CodeExport large = await CodeExports.PrepareAsync(
                    Draft("POST", Url, string.Empty, bytes: over), language, inline: false);
                using var stream = new MemoryStream();

                Assert.Throws<ArgumentException>(
                    () => RequestCodeRenderer.Write(empty, new CodeBodyFile(1), stream, CancellationToken.None));
                Assert.Throws<ArgumentOutOfRangeException>(
                    () => RequestCodeRenderer.Write(large, null, stream, CancellationToken.None));
                Assert.Equal(0, stream.Length);
            }
        }

        [Fact]
        public async Task Write_ThatIsCancelled_WritesNothing()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            foreach (CodeLanguage language in RequestCodeExportOperation.Languages)
            {
                CodeExport export = await CodeExports.PrepareAsync(Draft("POST", Url, string.Empty, "x"), language);
                using var stream = new MemoryStream();

                Assert.ThrowsAny<OperationCanceledException>(
                    () => RequestCodeRenderer.Write(export, null, stream, cancellation.Token));
                Assert.Equal(0, stream.Length);
            }
        }

        [Theory]
        [MemberData(nameof(LanguageNames))]
        public async Task ABodyWithIncludeTokens_IsExportedAsItsBytes_AndNoTokenIsInterpreted(string name)
        {
            const string Template = "a<@INCLUDE *C:\\xmat-include-canary\\part.bin*@>b";
            CodeExport export = await CodeExports.PrepareAsync(
                Draft("POST", Url, "Content-Type: text/plain", Template), CodeExports.Language(name));

            string text = CodeExports.Text(export);

            Assert.Equal(Encoding.UTF8.GetBytes(Template), export.Body.ToArray());
            Assert.DoesNotContain("INCLUDE", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("xmat-include-canary", text, StringComparison.OrdinalIgnoreCase);
        }

        private static RequestReplayDraft Draft(
            string method, string url, string headers, string text = null, byte[] bytes = null) =>
            ReplayWireCases.Draft(method, url, headers, text, bytes);

        private static bool Exits(string powerShellLine) => Regex.IsMatch(
            Regex.Replace(powerShellLine, "'(?:[^']|'')*'", "''").Split('#')[0], @"\bexit\b", RegexOptions.IgnoreCase);

        private static string Hostile(string kind) => kind switch
        {
            "cr" => "\r",
            "lf" => "\n",
            "nul" => "\0",
            "lone-surrogate" => new string((char)0xD800, 1),
            "non-bmp" => char.ConvertFromUtf32(0x1F600),
            "quote" => "\"",
            "paren" => "(x)",
            "backtick" => "`",
            "dollar" => "$x",
            "single-quote" => "'",
            "pipe" => "|",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        private static HttpRequestMessage SentByXmat(RequestReplayDraft draft)
        {
            try
            {
                draft.ValidateStructure();
                return draft.CreateRequestToSend();
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                return null;
            }
        }

        private static CodeExportRequest Refused(string name, CodeLanguage language)
        {
            Assert.True(ReplayConnectTo.TryParse("192.0.2.10:443", out ReplayConnectTo connectTo));
            Assert.True(ReplayProxy.TryParse("http://192.0.2.20:3128", out ReplayProxy proxy));
            Assert.True(ReplayClientCertificate.TryParse(new string('A', 40), out ReplayClientCertificate certificate));
            RequestReplayDraft get = Draft("GET", Url, "X-A: 1");
            RequestReplayDraft headBody = Draft("HEAD", Url, "X-A: 1", "body");
            RequestReplayDraft controlHeader = Draft("GET", Url, "X-OverrideHost: a.test");
            RequestReplayDraft overInline = Draft(
                "POST", Url, "X-A: 1", bytes: new byte[RequestCodeExportOperation.MaxInlineBodyBytes + 1]);
            return name switch
            {
                "incomplete" => CodeExports.Request(Incomplete(Url), language),
                "incomplete-and-scoped" => CodeExports.Request(Incomplete("http://[fe80::1%12]/x"), language),
                "scoped-ipv6" => CodeExports.Request(Draft("GET", "http://[fe80::1%12]/x", "X-A: 1"), language),
                "inline-too-large" => CodeExports.Request(overInline, language),
                "inline-too-large-and-proxy" => new(overInline, new ReplayTransportOptions(Proxy: proxy), 0, language),
                "file-too-large" => CodeExports.Request(
                    Draft("POST", Url, "X-A: 1", bytes: new byte[RequestCodeExportOperation.MaxBodyFileBytes + 1]),
                    language,
                    inline: false),
                "control-header" => CodeExports.Request(controlHeader, language),
                "control-header-and-proxy" => new(controlHeader, new ReplayTransportOptions(Proxy: proxy), 0, language),
                "non-ascii-header" => CodeExports.Request(Draft("GET", Url, "X-A: caf\u00e9"), language),
                "http2-cleartext" => CodeExports.Request(get, language, ReplayHttpVersion.Http2),
                "connect-to" => new(get, new ReplayTransportOptions(ConnectTo: connectTo), 0, language),
                "proxy" => new(get, new ReplayTransportOptions(Proxy: proxy), 0, language),
                "client-certificate" => new(
                    get, new ReplayTransportOptions(ClientCertificate: certificate), 0, language),
                "windows-auth" => new(get, new ReplayTransportOptions(WindowsAuth: true), 0, language),
                "redirects" => new(get, new ReplayTransportOptions(), 1, language),
                "numbered-url" => CodeExports.Request(Draft("GET", "http://127.0.0.1:9/items/#", "X-A: 1"), language),
                "http2-exact" => CodeExports.Request(
                    Draft("GET", "https://127.0.0.1:9/x", "X-A: 1"), language, ReplayHttpVersion.Http2),
                "auto-https" => CodeExports.Request(Draft("GET", "https://127.0.0.1:9/x", "X-A: 1"), language),
                "proxy-and-head-body" => new(headBody, new ReplayTransportOptions(Proxy: proxy), 0, language),
                "head-body" => CodeExports.Request(headBody, language),
                _ => throw new ArgumentOutOfRangeException(nameof(name)),
            };
        }

        private static RequestReplayDraft Incomplete(string url)
        {
            RequestReplayDraft draft = RequestReplayDraft.FromRequestFile(new RequestFileContent(
                RequestFileProfile.Template, "GET", null, ReplayHttpVersion.Auto, null, [],
                new RequestOmissions(false, true, true, false)));
            draft.Url = url;
            return draft;
        }
    }
}
