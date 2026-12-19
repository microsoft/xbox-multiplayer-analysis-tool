// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using XMAT.AgentAccess;
using static XMAT.Tests.Replay.IncludeTestSupport;

namespace XMAT.Tests
{
    // xmat_preview_replay with an includeTemplate body: its <@INCLUDE@> tokens resolve only from the entries that the
    // request supplies, which every bound counts, used or not; no file is opened or probed, a token without an entry
    // never falls back to disk, and the reply holds no path, content or hash.
    public partial class AgentMcpIntegrationTests
    {
        private const string IncludeUrl = "http://127.0.0.1:9/previewinclude";

        // A file at a token's path, which nobody else may open, and a drive that this PC does not have: neither is
        // opened or probed, so only the supplied entries decide the bytes, matched to tokens in any case. A token
        // without an entry is unauthorized, never read from the file that it names. The reply counts tokens and files
        // only, and nothing that was supplied reaches the log.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnIncludeTemplate_IsResolvedFromItsSuppliedEntriesOnly(bool headless)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                var tools = Complete(client.ListToolsAsync().AsTask());
                var tool = tools.Single(item => item.Name == PreviewTool).ProtocolTool;
                Assert.Contains("includeTemplate", tool.Description, StringComparison.Ordinal);
                Assert.Contains("includes: {uses, files}", tool.Description, StringComparison.Ordinal);
                foreach (string word in new[] { "send", "compose", "include" })
                {
                    Assert.DoesNotContain(tools, item => item.Name.Contains(word, StringComparison.Ordinal));
                }

                var marker = LogMarker();
                string held = Path.Join(fixture.Directory, "previewcanary.bin");
                File.WriteAllBytes(held, new byte[100]);
                string absent = MissingDriveLetter() + @":\previewcanary\b.bin";
                byte[] a = Encoding.UTF8.GetBytes("previewcanary-a");
                byte[] b = { 0, 1, 2 };
                string tokens = Token(held) + "|" + Token(absent, base64: true) + "|" + Token(held.ToUpperInvariant());
                object[] entries = { IncludeEntry(held, a), IncludeEntry(absent, b) };
                JsonElement resolved;
                JsonElement missing;

                using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    resolved = PreviewContent(client, IncludeRequest("<" + tokens + ">", entries));
                    missing = PreviewContent(client, IncludeRequest(Token(held), IncludeEntry(absent, b)));
                }

                string bytes = (4 + a.Length + 4 + a.Length).ToString(CultureInfo.InvariantCulture);
                Assert.Equal("previewed", resolved.GetProperty("state").GetString());
                // As the client gets it, after the reply's projection, which zeroes the numbers of fields whose names
                // suggest a secret: uses counts the tokens that resolved.
                Assert.Equal(
                    "{\"encoding\":\"includeTemplate\",\"bytes\":" + bytes +
                        ",\"complete\":true,\"includes\":{\"uses\":3,\"files\":2}}",
                    resolved.GetProperty("body").GetRawText());
                Assert.Equal(("invalid", "replay.include.unauthorized"), StateAndCode(missing));
                Assert.DoesNotContain(PreviewCanary, LoggedSince(marker), StringComparison.OrdinalIgnoreCase);
            });
        }

        // A template that cannot be resolved is invalid with the code that the composer and xmat give it: a token that
        // is not whole or in another case, no token, too many tokens, or a token without an entry. Its body has no
        // bytes and no includes.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IncludeTemplatesThatCannotBeResolved_AreInvalidWithTheirOwnCodes(bool headless)
        {
            WithPreviewHost(headless, true, true, fixture =>
            {
                const string Named = @"C:\previewcanary\a.bin";
                object entry = IncludeEntry(Named, new byte[] { 1 });
                string token = Token(Named);
                string other = Token(@"C:\previewcanary\b.bin");
                (object Request, string Code)[] refused =
                {
                    (IncludeRequest(token + "<@INCLUDE *previewcanary.bin*@>", entry), "replay.include.malformed"),
                    (IncludeRequest(token + "<@include *" + Named + "*@>", entry), "replay.include.malformed"),
                    (IncludeRequest(token + Token("C:\\previewcanary\\\u0085.bin"), entry), "replay.include.malformed"),
                    (IncludeRequest("previewcanary", entry), "replay.include.no-tokens"),
                    (IncludeRequest(string.Concat(Enumerable.Repeat(token, 129)), entry), "replay.include.too-many"),
                    (IncludeRequest(token + other, entry), "replay.include.unauthorized"),
                    (IncludeRequest(token), "replay.include.unauthorized"),
                };

                foreach ((object request, string code) in refused)
                {
                    var reply = PreviewContent(fixture.Client, request);
                    Assert.Equal(("invalid", code), StateAndCode(reply));
                    Assert.Equal(JsonValueKind.Null, reply.GetProperty("sends").ValueKind);
                    JsonElement body = reply.GetProperty("body");
                    Assert.Equal("includeTemplate", body.GetProperty("encoding").GetString());
                    Assert.Equal(JsonValueKind.Null, body.GetProperty("bytes").ValueKind);
                    Assert.False(body.TryGetProperty("includes", out _), code);
                }
            });
        }

        // Every bound counts what was supplied, not only what was used: all the entries together, an unused one
        // included, decode to at most 256 KiB, as the template does; the resolved body is bounded too, however few
        // bytes made it; and a request supplies at most 16 entries. Within each bound is previewed and beyond it is
        // refused.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IncludeBounds_CountEverySuppliedEntry_UsedOrNot(bool headless)
        {
            WithPreviewHost(headless, true, true, fixture =>
            {
                var client = fixture.Client;
                const int Bound = AgentDataApplication.MaximumPreviewBodyBytes;
                const string Used = @"C:\previewcanary\used.bin";
                const string Unused = @"C:\previewcanary\unused.bin";
                string token = Token(Used);
                object one = IncludeEntry(Used, new byte[1]);
                long Within(object request) =>
                    PreviewContent(client, request, "within").GetProperty("body").GetProperty("bytes").GetInt64();
                void Beyond(object request) =>
                    AssertPreviewError(PreviewCall(client, request, "beyond"), "LimitExceeded");

                Assert.Equal(1, Within(IncludeRequest(token, one, IncludeEntry(Unused, new byte[Bound - 1]))));
                Beyond(IncludeRequest(token, one, IncludeEntry(Unused, new byte[Bound])));

                string literal = new('t', Bound - token.Length);
                Assert.Equal(Bound - token.Length + 1, Within(IncludeRequest(token + literal, one)));
                Beyond(IncludeRequest(token + literal + "t", one));

                Assert.Equal(Bound, Within(IncludeRequest(token + token, IncludeEntry(Used, new byte[Bound / 2]))));
                Beyond(IncludeRequest(token + token, IncludeEntry(Used, new byte[(Bound / 2) + 1])));

                object[] others = Enumerable.Range(1, 16)
                    .Select(index => IncludeEntry($@"C:\previewcanary\f{index}.bin", new byte[1])).ToArray();
                Assert.Equal(1, Within(IncludeRequest(token, others.Take(15).Append(one).ToArray())));
                Beyond(IncludeRequest(token, others.Append(one).ToArray()));
            });
        }

        // An includeTemplate body takes exactly its includes, each exactly a path in the grammar and its canonical
        // Base64, every path once in any case; no other encoding takes includes. Anything else is InvalidRequest, and
        // echoes nothing.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IncludeEntriesOfAnotherShape_AreInvalidRequests(bool headless)
        {
            WithPreviewHost(headless, true, true, fixture =>
            {
                string path = JsonSerializer.Serialize(@"C:\previewcanary\a.bin");
                string share = JsonSerializer.Serialize(@"\\previewcanary\share\a.bin");
                string control = JsonSerializer.Serialize("C:\\previewcanary\u0085\\a.bin");
                string entry = "{\"path\":" + path + ",\"contentBase64\":\"AQ==\"}";
                string template = "\"encoding\":\"includeTemplate\",\"value\":" +
                    JsonSerializer.Serialize(Token(@"C:\previewcanary\a.bin"));
                static string Body(string members) =>
                    "{\"candidate\":{\"parsed\":{\"method\":\"POST\",\"url\":\"http://127.0.0.1:9/\",\"headers\":[]," +
                        "\"body\":{" + members + "}}},\"route\":{\"kind\":\"direct\"}}";
                string Includes(params string[] entries) =>
                    template + ",\"includes\":[" + string.Join(",", entries) + "]";
                string[] malformed =
                {
                    Body(template),
                    Body(template + ",\"includes\":{}"),
                    Body(template + ",\"includes\":null"),
                    Body(Includes(entry, entry)),
                    Body(Includes(entry, entry.Replace("a.bin", "A.BIN"))),
                    Body(Includes("{\"path\":\"previewcanary.bin\",\"contentBase64\":\"AQ==\"}")),
                    Body(Includes("{\"path\":" + share + ",\"contentBase64\":\"AQ==\"}")),
                    Body(Includes("{\"path\":" + control + ",\"contentBase64\":\"AQ==\"}")),
                    Body(Includes(entry.Replace("}", ",\"previewcanary\":1}"))),
                    Body(Includes("{\"path\":" + path + "}")),
                    Body(Includes("{\"path\":" + path + ",\"contentBase64\":\"AQ== \"}")),
                    Body(Includes("{\"path\":" + path + ",\"contentBase64\":\"AQ\"}")),
                    Body(Includes("{\"path\":" + path + ",\"contentBase64\":1}")),
                    Body(Includes(entry) + ",\"includes\":[]"),
                    Body("\"encoding\":\"utf8\",\"value\":\"x\",\"includes\":[]"),
                    Body("\"encoding\":\"base64\",\"value\":\"\",\"includes\":[]"),
                };

                for (var index = 0; index < malformed.Length; index++)
                {
                    JsonElement request = JsonDocument.Parse(malformed[index]).RootElement.Clone();
                    AssertPreviewError(PreviewCall(fixture.Client, request, "include-" + index), "InvalidRequest");
                }
            });
        }

        // A utf8 or base64 body is literal: an include token in it is its own bytes, and the file that it names is
        // never opened, although nobody else may open it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Utf8AndBase64Bodies_KeepIncludeTokensAsText(bool headless)
        {
            WithPreviewHost(headless, true, true, fixture =>
            {
                string held = Path.Join(fixture.Directory, "held.bin");
                File.WriteAllBytes(held, new byte[1000]);
                string text = Token(held) + Token(held, base64: true);
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
                string bytes = Encoding.UTF8.GetByteCount(text).ToString(CultureInfo.InvariantCulture);
                object utf8Request = new
                {
                    candidate = ParsedCandidate("POST", IncludeUrl, body: text),
                    route = DirectRoute,
                };
                object base64Request = new
                {
                    candidate = ParsedCandidate("POST", IncludeUrl, encoding: "base64", body: encoded),
                    route = DirectRoute,
                };
                JsonElement utf8;
                JsonElement base64;

                using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    utf8 = PreviewContent(fixture.Client, utf8Request);
                    base64 = PreviewContent(fixture.Client, base64Request);
                }

                string kept = ",\"bytes\":" + bytes + ",\"complete\":true}";
                Assert.Equal("{\"encoding\":\"utf8\"" + kept, utf8.GetProperty("body").GetRawText());
                Assert.Equal("{\"encoding\":\"base64\"" + kept, base64.GetProperty("body").GetRawText());
            });
        }

        private static object DirectRoute => new { kind = "direct" };

        // A parsed candidate whose body is an include template with these entries, sent directly.
        private static object IncludeRequest(string template, params object[] entries) => new
        {
            candidate = new
            {
                parsed = new
                {
                    method = "POST",
                    url = IncludeUrl,
                    headers = Array.Empty<object>(),
                    body = new { encoding = "includeTemplate", value = template, includes = entries },
                },
            },
            route = DirectRoute,
        };

        private static object IncludeEntry(string path, byte[] content) =>
            new { path, contentBase64 = Convert.ToBase64String(content) };

        private static (string State, string Code) StateAndCode(JsonElement reply) =>
            (reply.GetProperty("state").GetString(), reply.GetProperty("code").GetString());

        // A drive letter that this PC does not have, so that a path on it can only be a key.
        private static char MissingDriveLetter() => Enumerable.Range('D', 23)
            .Select(letter => (char)letter).Reverse().First(letter => !Directory.Exists(letter + @":\"));
    }
}
