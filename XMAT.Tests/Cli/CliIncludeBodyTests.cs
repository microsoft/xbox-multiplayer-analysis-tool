// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using XMAT.Cli;
using XMAT.Operations.Replay;
using XMAT.Tests.Proxy;
using static XMAT.Tests.Replay.IncludeTestSupport;

namespace XMAT.Tests.Cli
{
    // The body that --body-file, --expand-includes and --allow-include make (CliRequestBody), as replay, compose,
    // save-request and curl share it: the template is read as --body-file always is, then every token is checked before
    // any included file is read, and each allowed file is read once, by its allowed spelling, with what is left of 64
    // MiB. Allocation is measured here, so these run alone.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class CliIncludeBodyTests
    {
        private const string Canary = "XMATINCLUDECANARY13";
        private const string Template = "template.txt";
        private const string A = @"C:\data\a.bin";
        private const string B = @"C:\data\b.bin";

        [Fact]
        public async Task PrepareAsync_ResolvesTheTemplate_ReadingEachAllowedFileOnce_ByItsAllowedSpelling()
        {
            var templateReads = new List<(string Path, long MaxBytes)>();
            var includeReads = new List<(string Path, long MaxBytes)>();
            string text = Token(@"c:\DATA\A.BIN") + "-" + Token(B, base64: true) + "-" + Token(A);

            (CliRequestBody body, CliFailure failure) = await CliRequestBody.PrepareAsync(
                Expanding(A, B),
                Reader(templateReads, (Template, Encoding.UTF8.GetBytes(text))),
                Reader(includeReads, (A, new byte[] { 1, 2 }), (B, new byte[] { 3 })),
                CancellationToken.None);

            Assert.Null(failure);
            Assert.Equal(new[] { (Template, ReplayBodyFile.MaxBytes) }, templateReads);
            Assert.Equal(new[] { A, B }, includeReads.Select(read => read.Path));
            Assert.Equal(Concat(new byte[] { 1, 2 }, "-Aw==-"u8.ToArray(), new byte[] { 1, 2 }), body.Body);
            Assert.Null(body.Form);
        }

        // Whatever is wrong with the template, an ungranted, malformed or other-case token, no token at all, too many,
        // or text that is not strict UTF-8, is refused before any included file is read, with exit code 3 and a message
        // that repeats nothing of the template.
        [Theory]
        [InlineData("unauthorized", IncludeCodes.Unauthorized)]
        [InlineData("malformed", IncludeCodes.Malformed)]
        [InlineData("lowercase", IncludeCodes.Malformed)]
        [InlineData("no-tokens", IncludeCodes.NoTokens)]
        [InlineData("too-many", IncludeCodes.TooMany)]
        [InlineData("invalid-text", IncludeCodes.InvalidText)]
        public async Task PrepareAsync_RefusesATemplate_BeforeReadingAnyIncludedFile(string kind, string code)
        {
            string first = Token(A);
            byte[] template = kind switch
            {
                "unauthorized" => Encoding.UTF8.GetBytes(first + Token($@"C:\data\{Canary}.bin")),
                "malformed" => Encoding.UTF8.GetBytes(first + $"<@INCLUDE *{Canary}.bin*@>"),
                "lowercase" => Encoding.UTF8.GetBytes(first + $"<@include *{A}*@>"),
                "no-tokens" => Encoding.UTF8.GetBytes(Canary),
                "too-many" => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(first, 129))),
                _ => Concat(Encoding.UTF8.GetBytes(first + Canary), new byte[] { 0xC3, 0x28 }),
            };
            var includeReads = new List<(string Path, long MaxBytes)>();

            (CliRequestBody body, CliFailure failure) = await CliRequestBody.PrepareAsync(
                Expanding(A),
                Reader(new(), (Template, template)),
                Reader(includeReads, (A, new byte[] { 1 })),
                CancellationToken.None);

            Assert.Null(body);
            Assert.Equal((CliExitCodes.InvalidInput, code), (failure.ExitCode, failure.Code));
            Assert.Empty(includeReads);
            Assert.DoesNotContain(Canary, failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"\data\", failure.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Without --expand-includes the body file is sent as it is, tokens and bytes that are not UTF-8 included, and
        // no file that a token names is read.
        [Fact]
        public async Task PrepareAsync_WithoutAnExpansion_KeepsTheBodyFileAsItIs()
        {
            byte[] template = Concat(Encoding.UTF8.GetBytes(Token(A) + Token(B, base64: true)), new byte[] { 0xFF });
            var includeReads = new List<(string Path, long MaxBytes)>();

            (CliRequestBody body, CliFailure failure) = await CliRequestBody.PrepareAsync(
                new CliReplay(BodyFile: Template),
                Reader(new(), (Template, template)),
                Reader(includeReads, (A, new byte[] { 1 }), (B, new byte[] { 2 })),
                CancellationToken.None);

            Assert.Null(failure);
            Assert.Equal(template, body.Body);
            Assert.Empty(includeReads);
        }

        // The template is read with all of 64 MiB, as --body-file always is; each included file then gets what is left
        // once the literal bytes and its uses, base64 ones counted as four bytes for every three, are counted.
        [Fact]
        public async Task PrepareAsync_OffersTheTemplate64MiB_AndEachIncludedFileWhatIsLeftForItsUses()
        {
            var templateReads = new List<(string Path, long MaxBytes)>();
            var includeReads = new List<(string Path, long MaxBytes)>();
            string text = "12345" + Token(A) + Token(A, base64: true);

            (CliRequestBody body, _) = await CliRequestBody.PrepareAsync(
                Expanding(A),
                Reader(templateReads, (Template, Encoding.UTF8.GetBytes(text))),
                Reader(includeReads, (A, new byte[] { 7 })),
                CancellationToken.None);

            Assert.Equal((Template, ReplayBodyFile.MaxBytes), Assert.Single(templateReads));
            Assert.Equal((A, Largest(ReplayBodyFile.MaxBytes - 5, plain: 1, base64: 1)), Assert.Single(includeReads));
            Assert.Equal(Concat("12345"u8.ToArray(), new byte[] { 7 }, "Bw=="u8.ToArray()), body.Body);
        }

        // With xmat's own readers, on files under the test output: at 64 MiB, an included file one byte over what is
        // left for a plain and a base64 use of it is refused before it is read, so nothing of its size is allocated;
        // one that fits is taken whole.
        [Fact]
        public async Task PrepareAsync_AtTheLimit_RefusesAFileByteOver_WithoutAllocatingIt_AndTakesOneThatFits()
        {
            using var directory = new CliTestDirectory();
            string template = Path.Join(directory.Root, "template.txt");
            string large = Path.Join(directory.Root, "large.bin");
            File.WriteAllText(template, "x" + Token(large) + Token(large, base64: true));
            long fits = Largest(ReplayBodyFile.MaxBytes - 1, plain: 1, base64: 1);
            Sized(large, fits + 1);
            var replay = new CliReplay(BodyFile: template, ExpandIncludes: true, AllowIncludes: new[] { large });

            long before = GC.GetTotalAllocatedBytes(precise: true);
            (CliRequestBody refused, CliFailure failure) =
                await CliRequestBody.PrepareAsync(replay, CancellationToken.None);
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

            Assert.Null(refused);
            Assert.Equal(IncludeCodes.TooLarge, failure.Code);
            Assert.True(allocated < 16L * 1024 * 1024, $"Refusing the file allocated {allocated} bytes.");

            File.Delete(large);
            Sized(large, fits);
            (CliRequestBody body, CliFailure none) = await CliRequestBody.PrepareAsync(replay, CancellationToken.None);

            Assert.Null(none);
            Assert.Equal(1 + fits + Base64Length(fits), body.Body.LongLength);
            Assert.True(body.Body.LongLength <= ReplayBodyFile.MaxBytes);
        }

        // Why an included file could not be used is said with its own code, exit code 3, and no later file is read.
        [Theory]
        [InlineData(IncludeCodes.NotFound)]
        [InlineData(IncludeCodes.UnsupportedFile)]
        [InlineData(IncludeCodes.Unreadable)]
        [InlineData(IncludeCodes.TooLarge)]
        public async Task PrepareAsync_SaysWhyAnIncludedFileCouldNotBeUsed(string code)
        {
            var reads = new List<string>();
            Task<ReplayBodyRead> Include(string path, long maxBytes, CancellationToken token)
            {
                reads.Add(path);
                return Task.FromResult(ReplayBodyRead.Failed(code));
            }

            (CliRequestBody body, CliFailure failure) = await CliRequestBody.PrepareAsync(
                Expanding(A, B),
                Reader(new(), (Template, Encoding.UTF8.GetBytes(Token(A) + Token(B)))),
                Include,
                CancellationToken.None);

            Assert.Null(body);
            Assert.Equal((CliExitCodes.InvalidInput, code), (failure.ExitCode, failure.Code));
            Assert.Equal(new[] { A }, reads);
            Assert.DoesNotContain(@"\data\", failure.Message, StringComparison.OrdinalIgnoreCase);
        }

        // A template that cannot be read keeps --body-file's own codes, and nothing else is read.
        [Fact]
        public async Task PrepareAsync_ATemplateThatCannotBeRead_KeepsTheBodyFilesCode()
        {
            var includeReads = new List<(string Path, long MaxBytes)>();

            (CliRequestBody body, CliFailure failure) = await CliRequestBody.PrepareAsync(
                Expanding(A), Reader(new()), Reader(includeReads, (A, new byte[] { 1 })), CancellationToken.None);

            Assert.Null(body);
            Assert.Equal(ReplayBodyFile.NotFoundCode, failure.Code);
            Assert.Empty(includeReads);
        }

        // A template is at most 64 MiB, as every --body-file is: one of exactly 64 MiB is expanded, and one a byte
        // longer is refused as the body file that it is, before any included file is read.
        [Fact]
        public async Task PrepareAsync_ExpandsATemplateOf64MiB_AndRefusesAByteMore_BeforeReadingAnInclude()
        {
            var includeReads = new List<(string Path, long MaxBytes)>();
            byte[] most = Utf8Bytes(IncludeTemplate.MaxTemplateBytes, Token(A));

            (CliRequestBody body, CliFailure failure) = await CliRequestBody.PrepareAsync(
                Expanding(A), Reader(new(), (Template, most)), Reader(includeReads, (A, new byte[] { 7 })),
                CancellationToken.None);

            Assert.Null(failure);
            Assert.Equal((A, (long)Token(A).Length), Assert.Single(includeReads));
            Assert.Equal(IncludeTemplate.MaxTemplateBytes - Token(A).Length + 1, body.Body.LongLength);

            includeReads.Clear();
            byte[] over = Utf8Bytes(IncludeTemplate.MaxTemplateBytes + 1, Token(A));
            (body, failure) = await CliRequestBody.PrepareAsync(
                Expanding(A), Reader(new(), (Template, over)), Reader(includeReads, (A, new byte[] { 7 })),
                CancellationToken.None);

            Assert.Null(body);
            Assert.Equal((CliExitCodes.InvalidInput, ReplayBodyFile.TooLargeCode), (failure.ExitCode, failure.Code));
            Assert.Empty(includeReads);
        }

        // The run's cancellation reaches the reads: a run cancelled while a file is included reads nothing more.
        [Fact]
        public async Task PrepareAsync_StopsWhenTheRunIsCancelled()
        {
            using var cancellation = new CancellationTokenSource();
            var reads = new List<string>();
            Task<ReplayBodyRead> Include(string path, long maxBytes, CancellationToken token)
            {
                reads.Add(path);
                cancellation.Cancel();
                return Task.FromResult(new ReplayBodyRead(new byte[] { 1 }, null));
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CliRequestBody.PrepareAsync(
                Expanding(A, B),
                Reader(new(), (Template, Encoding.UTF8.GetBytes(Token(A) + Token(B)))),
                Include,
                cancellation.Token));

            Assert.Equal(new[] { A }, reads);
        }

        private static CliReplay Expanding(params string[] allowed) =>
            new(BodyFile: Template, ExpandIncludes: true, AllowIncludes: allowed);

        // Files by exact path, read as xmat reads them: refused as too large when longer than the offer.
        private static Func<string, long, CancellationToken, Task<ReplayBodyRead>> Reader(
            List<(string Path, long MaxBytes)> reads, params (string Path, byte[] Content)[] files) =>
            (path, maxBytes, token) =>
            {
                token.ThrowIfCancellationRequested();
                reads.Add((path, maxBytes));
                byte[] content = files.FirstOrDefault(file => file.Path == path).Content;
                return Task.FromResult(content == null
                    ? ReplayBodyRead.Failed(ReplayBodyFile.NotFoundCode)
                    : content.LongLength > maxBytes
                        ? ReplayBodyRead.Failed(ReplayBodyFile.TooLargeCode)
                        : new ReplayBodyRead(content.ToArray(), null));
            };
    }
}
