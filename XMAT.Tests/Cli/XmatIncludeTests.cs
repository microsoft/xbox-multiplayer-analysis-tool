// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using XMAT.Operations.Replay;
using XMAT.Tests.Proxy;
using XMAT.Tests.Replay;
using static XMAT.Tests.Replay.IncludeTestSupport;

namespace XMAT.Tests.Cli
{
    // <@INCLUDE@> from xmat's command line, run as child processes against loopback servers in the test process: what
    // --expand-includes sends, saves and exports, byte for byte; what it refuses before any included file is opened,
    // shown by files that nobody else may open; and that without it every token is text. Nothing leaves the machine.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class XmatIncludeTests
    {
        private const string Canary = "XMATINCLUDECANARY31";

        // Compose sends the resolved template, the same bytes for every number of a sequence, and a token in another
        // case takes its allowed file. The output says that an expansion was asked for, and names no file or content.
        [Fact]
        public async Task Compose_SendsTheResolvedTemplate_ForEveryNumber()
        {
            using var directory = new CliTestDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            byte[] a = { 0, 1, 2, 255 };
            byte[] b = Encoding.UTF8.GetBytes(Canary);
            string first = Write(directory, "a.bin", a);
            string second = Write(directory, "b.txt", b);
            string text = "a=" + Token(first) + "&b=" + Token(second, base64: true);
            string template = Write(directory, "template.txt", Utf8(text + "&" + Token(first.ToUpperInvariant())));
            byte[] expected = Concat(
                "a="u8.ToArray(), a, "&b="u8.ToArray(), Utf8(Convert.ToBase64String(b)), "&"u8.ToArray(), a);

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "compose", "--url", server.Origin + "/upload/#", "--sequence", "1-2",
                "--method", "POST", "--allow-unsafe-methods", "--body-file", template, "--expand-includes",
                "--allow-include", first, "--allow-include", second, "--out", "results");

            CliAssert.ExitCode(0, run);
            Assert.Equal(2, server.Requests.Count);
            Assert.All(server.Requests, request => Assert.Equal(expected, request.Body));
            AssertReported(run, expanded: true, allowed: 2);
            string summary = File.ReadAllText(Path.Join(directory.Root, "results", "summary.json"));
            foreach (string written in new[] { run.Stdout, run.Stderr, summary })
            {
                Assert.DoesNotContain(Canary, written, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(directory.Name, written, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("a.bin", written, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Replay sends the resolved template in place of the captured body, whose own token is never read: only the
        // --body-file is a template.
        [Fact]
        public async Task Replay_SendsTheResolvedTemplate_AndNeverReadsACapturedToken()
        {
            using var directory = new CliTestDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            string held = Write(directory, "held.bin", new byte[] { 9 });
            string allowed = Write(directory, "a.bin", new byte[] { 1, 2 });
            var captured = new CapturedExchange(
                "POST", server.Origin + "/item", "Content-Type: text/plain\r\n", Utf8(Token(held)));
            string input = ReplayCaptures.WriteSaz(directory.Root, "capture.saz", captured);
            string template = Write(directory, "template.txt", Utf8("[" + Token(allowed) + "]"));
            XmatRun run;

            using (Lock(held))
            {
                run = await XmatProcess.RunAsync(
                    directory.Root, "replay", input, "--request", "1", "--allow-unsafe-methods",
                    "--body-file", template, "--expand-includes", "--allow-include", allowed, "--out", "results");
            }

            CliAssert.ExitCode(0, run);
            Assert.Equal(new byte[] { (byte)'[', 1, 2, (byte)']' }, Assert.Single(server.Requests).Body);
        }

        // Save-request and curl keep the resolved bytes exactly: the request file's body and the script's body file,
        // and the script never names a token or a path. Both report the expansion.
        [Fact]
        public async Task SaveRequestAndCurl_KeepTheResolvedBytes_ByteForByte()
        {
            using var directory = new CliTestDirectory();
            byte[] a = { 0, 13, 10, 255 };
            string file = Write(directory, "a.bin", a);
            string template = Write(directory, "template.txt", Utf8("x" + Token(file) + Token(file, base64: true)));
            byte[] expected = Concat("x"u8.ToArray(), a, Utf8(Convert.ToBase64String(a)));
            string[] edits =
            {
                "--url", "http://127.0.0.1:9/upload", "--method", "POST", "--body-file", template,
                "--expand-includes", "--allow-include", file, "--include-sensitive",
            };

            XmatRun saved = await XmatProcess.RunAsync(directory.Root, Command("save-request", edits, "saved"));
            XmatRun exported = await XmatProcess.RunAsync(directory.Root, Command("curl", edits, "exported"));

            CliAssert.ExitCode(0, saved);
            CliAssert.ExitCode(0, exported);
            Assert.Equal(expected, SavedBody(directory, "saved"));
            Assert.Equal(expected, File.ReadAllBytes(Path.Join(directory.Root, "exported", "bodies", "00001.bin")));
            string script = File.ReadAllText(Path.Join(directory.Root, "exported", "scripts", "00001.ps1"));
            Assert.DoesNotContain("<@INCLUDE", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(directory.Name, script, StringComparison.OrdinalIgnoreCase);
            AssertReported(saved, expanded: true, allowed: 1);
            AssertReported(exported, expanded: true, allowed: 1);
        }

        // Without --expand-includes, a body file is sent, saved and exported as it is, tokens and bytes that are not
        // UTF-8 included, and the files that its tokens name are never opened, although nobody else may open them.
        [Fact]
        public async Task WithoutAnExpansion_EveryTokenIsSentSavedAndExportedAsTyped()
        {
            using var directory = new CliTestDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            string held = Write(directory, "held.bin", new byte[] { 9 });
            string tokens = Token(held) + Token(held, base64: true) + "<@include *x*@>";
            byte[] typed = Concat(Utf8(tokens), new byte[] { 0xFF });
            string body = Write(directory, "template.txt", typed);
            string[] edits = { "--method", "POST", "--body-file", body };
            string[] send = edits.Concat(new[] { "--url", server.Origin + "/x", "--allow-unsafe-methods" }).ToArray();
            string[] keep = edits.Concat(new[] { "--url", "http://127.0.0.1:9/x", "--include-sensitive" }).ToArray();
            XmatRun sent;
            XmatRun saved;
            XmatRun exported;

            using (Lock(held))
            {
                sent = await XmatProcess.RunAsync(directory.Root, Command("compose", send, "sent"));
                saved = await XmatProcess.RunAsync(directory.Root, Command("save-request", keep, "saved"));
                exported = await XmatProcess.RunAsync(directory.Root, Command("curl", keep, "exported"));
            }

            CliAssert.ExitCode(0, sent);
            CliAssert.ExitCode(0, saved);
            CliAssert.ExitCode(0, exported);
            Assert.Equal(typed, Assert.Single(server.Requests).Body);
            Assert.Equal(typed, SavedBody(directory, "saved"));
            Assert.Equal(typed, File.ReadAllBytes(Path.Join(directory.Root, "exported", "bodies", "00001.bin")));
        }

        // A run without an expansion reports none.
        [Fact]
        public async Task TheReport_SaysWhenNoExpansionWasAskedFor()
        {
            using var directory = new CliTestDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());

            XmatRun run = await XmatProcess.RunAsync(
                directory.Root, "compose", "--url", server.Origin + "/x", "--out", "results");

            CliAssert.ExitCode(0, run);
            AssertReported(run, expanded: false, allowed: 0);
        }

        // A template refused for what it says is refused before any included file is opened: the allowed file, which
        // nobody else may open and which comes first, would otherwise make the run fail as unreadable. Nothing is sent,
        // reserved or named.
        [Theory]
        [InlineData("unauthorized", "replay.include.unauthorized")]
        [InlineData("malformed", "replay.include.malformed")]
        [InlineData("no-tokens", "replay.include.no-tokens")]
        [InlineData("invalid-text", "replay.include.invalid-text")]
        public async Task ATemplateThatCannotBeExpanded_IsRefusedBeforeAnyFileIsOpened(string kind, string code)
        {
            using var directory = new CliTestDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            string held = Write(directory, "held.bin", new byte[] { 9 });
            byte[] text = kind switch
            {
                "unauthorized" => Utf8(Token(held) + Token(Path.Join(directory.Root, Canary + ".bin"))),
                "malformed" => Utf8(Token(held) + "<@INCLUDE *" + Canary + ".bin*@>"),
                "no-tokens" => Utf8(Canary),
                _ => Concat(Utf8(Token(held) + Canary), new byte[] { 0xC3, 0x28 }),
            };
            string template = Write(directory, "template.txt", text);
            XmatRun run;

            using (Lock(held))
            {
                run = await XmatProcess.RunAsync(directory.Root, Expanding(server, template, held));
            }

            AssertRefused(run, code, server, directory);
            Assert.DoesNotContain(Canary, run.Stdout + run.Stderr, StringComparison.OrdinalIgnoreCase);
        }

        // A file that cannot be included is refused with its own code before anything is sent or reserved: one that is
        // missing, a folder, one behind a junction, one that another program can still write, and one that does not fit
        // in what the template leaves of 64 MiB, which is refused before it is read.
        [Theory]
        [InlineData("missing", "replay.include.not-found")]
        [InlineData("folder", "replay.include.unreadable")]
        [InlineData("junction", "replay.include.unsupported-file")]
        [InlineData("written", "replay.include.unreadable")]
        [InlineData("too-large", "replay.include.too-large")]
        public async Task AFileThatCannotBeIncluded_SendsAndReservesNothing(string kind, string code)
        {
            using var directory = new CliTestDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            string path = Path.Join(directory.Root, "part.bin");
            FileStream writer = null;
            switch (kind)
            {
                case "folder":
                    Directory.CreateDirectory(path);
                    break;
                case "junction":
                {
                    string real = Directory.CreateDirectory(Path.Join(directory.Root, "real")).FullName;
                    File.WriteAllBytes(Path.Join(real, "part.bin"), new byte[] { 1 });
                    Links.Junction(Path.Join(directory.Root, "link"), real);
                    path = Path.Join(directory.Root, "link", "part.bin");
                    break;
                }

                case "written":
                    File.WriteAllBytes(path, new byte[] { 1 });
                    writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                    break;
                case "too-large":
                    Sized(path, ReplayBodyFile.MaxBytes);
                    break;
            }

            string template = Write(directory, "template.txt", Utf8("x" + Token(path)));
            XmatRun run;
            try
            {
                run = await XmatProcess.RunAsync(directory.Root, Expanding(server, template, path));
            }
            finally
            {
                writer?.Dispose();
            }

            AssertRefused(run, code, server, directory);
        }

        // Curl checks --include-sensitive before it reads anything: neither the template nor an included file is
        // opened, although nobody else may open them.
        [Fact]
        public async Task Curl_WithoutConsent_OpensNeitherTheTemplateNorAnIncludedFile()
        {
            using var directory = new CliTestDirectory();
            string held = Write(directory, "held.bin", new byte[] { 1 });
            string template = Write(directory, "template.txt", Utf8(Token(held)));
            XmatRun run;

            using (Lock(held))
            using (Lock(template))
            {
                run = await XmatProcess.RunAsync(
                    directory.Root, "curl", "--url", "http://127.0.0.1:9/x", "--method", "POST",
                    "--body-file", template, "--expand-includes", "--allow-include", held, "--out", "denied");
            }

            CliAssert.ExitCode(3, run);
            Assert.Equal(new[] { "replay.curl.consent-required" }, run.ErrorCodes());
            Assert.False(Directory.Exists(Path.Join(directory.Root, "denied")));
        }

        // Compose of the template with one allowed file, to the loopback server, published to results.
        private static string[] Expanding(LoopbackHttpServer server, string template, string allowed) =>
            new[]
            {
                "compose", "--url", server.Origin + "/x", "--method", "POST", "--allow-unsafe-methods",
                "--body-file", template, "--expand-includes", "--allow-include", allowed, "--out", "results",
            };

        // A refusal before anything is sent or reserved: exit code 3 with this one code, and no path in the output.
        private static void AssertRefused(
            XmatRun run, string code, LoopbackHttpServer server, CliTestDirectory directory)
        {
            CliAssert.ExitCode(3, run);
            Assert.Equal(new[] { code }, run.ErrorCodes());
            Assert.Equal(0, server.Connections);
            Assert.False(Directory.Exists(Path.Join(directory.Root, "results")));
            CliAssert.NoStagingFolders(directory.Root);
            Assert.DoesNotContain(directory.Name, run.Stdout + run.Stderr, StringComparison.OrdinalIgnoreCase);
        }

        // What the report says of an expansion: whether --expand-includes was given and how many files were allowed.
        private static void AssertReported(XmatRun run, bool expanded, int allowed)
        {
            JsonElement options = run.Json().GetProperty("options");
            Assert.Equal(expanded, options.GetProperty("expandIncludes").GetBoolean());
            Assert.Equal(allowed, options.GetProperty("allowIncludes").GetInt32());
        }

        // The command, its options, then --out.
        private static string[] Command(string command, string[] options, string output) =>
            new[] { command }.Concat(options).Concat(new[] { "--out", output }).ToArray();

        private static byte[] SavedBody(CliTestDirectory directory, string output)
        {
            byte[] saved = File.ReadAllBytes(Path.Join(directory.Root, output, "requests", "00001.json"));
            return RequestFileReader.Read(saved).Content.Body;
        }

        private static string Write(CliTestDirectory directory, string name, byte[] content)
        {
            string path = Path.Join(directory.Root, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        // A file that nobody else may open while the stream is held.
        private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

        private static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);
    }
}
