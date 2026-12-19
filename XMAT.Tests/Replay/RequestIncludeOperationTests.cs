// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.Tests.Cli;
using static XMAT.Tests.Replay.IncludeTestSupport;

namespace XMAT.Tests.Replay
{
    // The shared resolution of an <@INCLUDE@> template (RequestIncludeOperation): only granted files are read, each
    // once, by the grant's own spelling, with the most bytes that still fit in 64 MiB for all its uses; included bytes
    // are never expanded again; a refusal reads nothing; and the resolved body is a snapshot that the resolver owns and
    // hands over once. Files here are read through a recording reader, except those in a case-sensitive folder;
    // IncludeFilesTests reads real ones.
    public sealed class RequestIncludeOperationTests
    {
        private const string A = @"C:\data\a.bin";
        private const string B = @"C:\data\b.bin";

        [Fact]
        public async Task Resolve_ReplacesEachToken_WithItsFilesBytesOrTheirBase64_AndKeepsEveryOtherByte()
        {
            byte[] a = { 0, 1, 2, 255, 13, 10 };
            byte[] b = "h\u00e9llo"u8.ToArray();
            var files = new RecordingFiles().With(A, a).With(B, b);

            OperationResult<ResolvedIncludeBody> result = await ResolveAsync(
                "head" + Token(A) + "mid" + Token(B, base64: true) + "tail", new[] { A, B }, files.ReadAsync);

            Assert.True(result.Succeeded);
            byte[] expected = Concat(
                "head"u8.ToArray(), a, "mid"u8.ToArray(), Ascii(Convert.ToBase64String(b)), "tail"u8.ToArray());
            ResolvedIncludeBody body = result.Value;
            Assert.Equal(expected, body.Body.ToArray());
            Assert.Equal((expected.LongLength, 2), (body.Length, body.Tokens));
            Assert.Equal(
                new[] { new IncludedFile("a.bin", a.Length), new IncludedFile("b.bin", b.Length) }, body.Files);
        }

        // A file is read once, where it is first named, and every token that names it takes those same bytes.
        [Fact]
        public async Task Resolve_ReadsEachGrantOnce_InFirstAppearanceOrder_AndEveryTokenUsesThatSnapshot()
        {
            byte[] a = { 1, 2, 3 };
            var files = new RecordingFiles().With(A, a).With(B, new byte[] { 9 });

            OperationResult<ResolvedIncludeBody> result = await ResolveAsync(
                Token(B) + Token(A) + "|" + Token(A, base64: true) + "|" + Token(A), new[] { A, B }, files.ReadAsync);

            Assert.Equal(new[] { B, A }, files.Reads.Select(read => read.Path));
            Assert.Equal(Concat(new byte[] { 9 }, a, "|AQID|"u8.ToArray(), a), result.Value.Body.ToArray());
            Assert.Equal(4, result.Value.Tokens);
        }

        // A token matches its grant whatever its case, and the file is opened by the grant's spelling, which the user
        // or the command line named: never by the token's, which, in a case-sensitive folder, could name another file.
        [Fact]
        public async Task Resolve_ReadsTheGrantsOwnSpelling_NeverTheTokens()
        {
            const string Grant = @"C:\Data\Upload.BIN";
            var files = new RecordingFiles().With(Grant, new byte[] { 7 });

            OperationResult<ResolvedIncludeBody> result = await ResolveAsync(
                Token(@"c:\data\upload.bin") + Token(@"C:\DATA\UPLOAD.bin"), new[] { Grant }, files.ReadAsync);

            Assert.Equal(new[] { Grant }, files.Reads.Select(read => read.Path));
            Assert.Equal(new byte[] { 7, 7 }, result.Value.Body.ToArray());
            Assert.Equal(new IncludedFile("Upload.BIN", 1), Assert.Single(result.Value.Files));
        }

        // The same with real files, in a folder that tells names apart by case, where the token's spelling names
        // another file: the allowed file is read, and the one that the token spells is not.
        [CaseSensitiveFolderFact]
        public async Task Resolve_InACaseSensitiveFolder_ReadsTheGrantedFile_NotTheOneThatTheTokenSpells()
        {
            using var directory = new CliTestDirectory();
            string folder = Directory.CreateDirectory(Path.Join(directory.Root, "cased")).FullName;
            CaseSensitiveFolders.Enable(folder);
            string granted = Path.Join(folder, "upload.bin");
            string spelled = Path.Join(folder, "UPLOAD.bin");
            File.WriteAllBytes(granted, new byte[] { 1 });
            File.WriteAllBytes(spelled, new byte[] { 2 });

            OperationResult<ResolvedIncludeBody> result = await ResolveAsync(
                Token(spelled) + Token(granted), new[] { granted }, IncludeFiles.ReadAsync);

            Assert.Equal(new byte[] { 1, 1 }, result.Value.Body.ToArray());
            Assert.Equal(new IncludedFile("upload.bin", 1), Assert.Single(result.Value.Files));
        }

        // Every token must have its grant before any file is read: a template that names one ungranted file reads none,
        // not even the granted files before it. A grant that no token uses is never read.
        [Fact]
        public async Task Resolve_RefusesATokenThatNoGrantNames_BeforeReadingAnything()
        {
            var files = new RecordingFiles().With(A, new byte[] { 1 }).With(B, new byte[] { 2 });

            OperationResult<ResolvedIncludeBody> refused = await ResolveAsync(
                Token(A) + Token(B), new[] { A }, files.ReadAsync);
            OperationResult<ResolvedIncludeBody> unused = await ResolveAsync(Token(A), new[] { B, A }, files.ReadAsync);

            AssertRefused(refused, IncludeCodes.Unauthorized);
            Assert.Equal(new[] { A }, files.Reads.Select(read => read.Path));
            Assert.Equal(new byte[] { 1 }, unused.Value.Body.ToArray());
        }

        // Grants are exact and distinct: two that differ only in case, a repeated one, or one outside the grammar are a
        // caller's mistake, refused before anything is read.
        [Theory]
        [InlineData(@"C:\data\a.bin", @"c:\DATA\A.BIN")]
        [InlineData(@"C:\data\a.bin", @"C:\data\a.bin")]
        [InlineData(@"C:\data\a.bin", @"\\server\share\a.bin")]
        [InlineData(@"C:\data\a.bin", "relative.bin")]
        public async Task Resolve_RefusesAmbiguousOrInvalidGrants_BeforeReadingAnything(string first, string second)
        {
            var files = new RecordingFiles().With(A, new byte[] { 1 });

            await Assert.ThrowsAnyAsync<ArgumentException>(
                () => ResolveAsync(Token(A), new[] { first, second }, files.ReadAsync));

            Assert.Empty(files.Reads);
        }

        // Each file is offered the most bytes that still fit in what is left of 64 MiB once every use of it is counted:
        // each plain use takes its length, and each base64 use four bytes for every three, or part of three. The
        // literal bytes are counted first, and each file takes what is left after the files before it.
        [Fact]
        public async Task Resolve_OffersEachFileTheLongestLengthThatFits_CountingEveryUseAndEveryBase64()
        {
            var files = new RecordingFiles().With(A, new byte[7]).With(B, new byte[5]);
            string text = "12345" + Token(A) + Token(A) + Token(A, base64: true) +
                Token(B) + Token(B, base64: true) + Token(B, base64: true);

            OperationResult<ResolvedIncludeBody> result = await ResolveAsync(text, new[] { A, B }, files.ReadAsync);
            var single = await ResolveAsync("x" + Token(A), new[] { A }, files.ReadAsync);

            long room = ReplayBodyFile.MaxBytes - 5;
            long afterA = room - ((2 * 7) + Base64Length(7));
            Assert.Equal(
                new[]
                {
                    (A, Largest(room, plain: 2, base64: 1)),
                    (B, Largest(afterA, plain: 1, base64: 2)),
                    (A, ReplayBodyFile.MaxBytes - 1),
                },
                files.Reads);
            Assert.Equal(5 + (2 * 7) + 12 + 5 + (2 * 8), result.Value.Length);
            Assert.True(single.Succeeded);
        }

        // The budget is filled exactly, never cut: a file that fits its offer exactly makes a body of exactly the
        // budget; a read that brings more than it was offered, as a file that grew, is refused; and literal bytes over
        // the budget are refused before any file is read.
        [Fact]
        public async Task Resolve_FillsItsBudgetExactly_AndRefusesAByteMore()
        {
            string text = "0123456789" + Token(A) + Token(A, base64: true);
            var fits = new RecordingFiles().With(A, new byte[38]);
            var unread = new RecordingFiles().With(A, new byte[1]);

            var exact = await ResolveAsync(text, new[] { A }, fits.ReadAsync, maxBodyBytes: 100);
            var grown = await ResolveAsync(
                text, new[] { A }, (_, _, _) => Task.FromResult(new ReplayBodyRead(new byte[39], null)),
                maxBodyBytes: 100);
            var literal = await ResolveAsync(text, new[] { A }, unread.ReadAsync, maxBodyBytes: 9);

            Assert.Equal((A, 38L), Assert.Single(fits.Reads));
            Assert.Equal(100, exact.Value.Length);
            AssertRefused(grown, IncludeCodes.TooLarge);
            AssertRefused(literal, IncludeCodes.TooLarge);
            Assert.Empty(unread.Reads);
        }

        // A file's own bytes are data: a token in them is never expanded, and the file that it names is never read.
        [Fact]
        public async Task Resolve_NeverExpandsATokenThatAnIncludedFileHolds()
        {
            byte[] nested = Encoding.UTF8.GetBytes(Token(B));
            var files = new RecordingFiles().With(A, nested).With(B, new byte[] { 1 });

            OperationResult<ResolvedIncludeBody> result = await ResolveAsync(
                "[" + Token(A) + "][" + Token(A, base64: true) + "]", new[] { A, B }, files.ReadAsync);

            Assert.Equal(new[] { A }, files.Reads.Select(read => read.Path));
            byte[] expected = Concat(
                "["u8.ToArray(), nested, "]["u8.ToArray(), Ascii(Convert.ToBase64String(nested)), "]"u8.ToArray());
            Assert.Equal(expected, result.Value.Body.ToArray());
            Assert.Equal((2, 1), (result.Value.Tokens, result.Value.Files.Length));
        }

        // Why a file could not be read is said with the include codes, data-free, and no later file is read.
        [Theory]
        [InlineData(ReplayBodyFile.NotFoundCode, IncludeCodes.NotFound)]
        [InlineData(ReplayBodyFile.UnreadableCode, IncludeCodes.Unreadable)]
        [InlineData(ReplayBodyFile.TooLargeCode, IncludeCodes.TooLarge)]
        [InlineData(IncludeCodes.NotFound, IncludeCodes.NotFound)]
        [InlineData(IncludeCodes.UnsupportedFile, IncludeCodes.UnsupportedFile)]
        [InlineData(IncludeCodes.Unreadable, IncludeCodes.Unreadable)]
        [InlineData(IncludeCodes.TooLarge, IncludeCodes.TooLarge)]
        [InlineData("replay.other", IncludeCodes.Unreadable)]
        public async Task Resolve_SaysWhyAFileCouldNotBeRead_AndReadsNoLaterFile(string read, string code)
        {
            var reads = new List<string>();

            var result = await ResolveAsync(Token(A) + Token(B), new[] { A, B }, (path, _, _) =>
            {
                reads.Add(path);
                return Task.FromResult(ReplayBodyRead.Failed(read));
            });

            AssertRefused(result, code);
            Assert.Equal(new[] { A }, reads);
        }

        // A resolution cancelled before it starts reads nothing; one cancelled while it reads reads nothing more and
        // gives no body. Each read gets the caller's cancellation.
        [Fact]
        public async Task Resolve_StopsWhenCancelled_AndReadsNothingMore()
        {
            using var cancellation = new CancellationTokenSource();
            var reads = new List<string>();
            CancellationToken seen = default;
            Task<ReplayBodyRead> Read(string path, long maxBytes, CancellationToken token)
            {
                reads.Add(path);
                seen = token;
                cancellation.Cancel();
                return Task.FromResult(new ReplayBodyRead(new byte[] { 1 }, null));
            }

            OperationResult<ResolvedIncludeBody> stopped = await ResolveAsync(
                Token(A) + Token(B), new[] { A, B }, Read, cancellationToken: cancellation.Token);
            OperationResult<ResolvedIncludeBody> before = await ResolveAsync(
                Token(A), new[] { A }, Read, cancellationToken: cancellation.Token);

            Assert.Equal((OperationOutcome.Cancelled, null), (stopped.Outcome, stopped.Value));
            Assert.Equal((OperationOutcome.Cancelled, null), (before.Outcome, before.Value));
            Assert.Equal(new[] { A }, reads);
            Assert.True(seen.IsCancellationRequested);
        }

        // The resolved body is the resolver's own array: what a reader keeps cannot change it, it is shown only
        // read-only, and it is handed over once, after which the snapshot holds nothing; its description stays.
        [Fact]
        public async Task TheSnapshot_OwnsItsBytes_AndHandsThemOverOnce()
        {
            byte[] read = { 1, 2, 3 };

            OperationResult<ResolvedIncludeBody> result = await ResolveAsync(
                Token(A), new[] { A }, (_, _, _) => Task.FromResult(new ReplayBodyRead(read, null)));
            ResolvedIncludeBody snapshot = result.Value;
            read[0] = 99;

            Assert.Equal(new byte[] { 1, 2, 3 }, snapshot.Body.ToArray());
            byte[] taken = snapshot.TakeBody();
            Assert.Equal(new byte[] { 1, 2, 3 }, taken);
            Assert.Throws<InvalidOperationException>(() => snapshot.TakeBody());
            Assert.Throws<InvalidOperationException>(() => snapshot.Body);
            Assert.Equal((3L, 1), (snapshot.Length, snapshot.Tokens));
            Assert.Equal(new IncludedFile("a.bin", 3), Assert.Single(snapshot.Files));
        }

        private static async Task<OperationResult<ResolvedIncludeBody>> ResolveAsync(
            string text,
            IReadOnlyList<string> grants,
            Func<string, long, CancellationToken, Task<ReplayBodyRead>> read,
            long maxBodyBytes = ReplayBodyFile.MaxBytes,
            CancellationToken cancellationToken = default)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            IncludeTemplateParse parse = IncludeTemplate.Parse(ref utf8, CancellationToken.None);
            Assert.True(parse.Succeeded, parse.Code);
            return await new RequestIncludeOperation().ExecuteAsync(
                new RequestIncludeRequest(parse.Template, grants, read, maxBodyBytes),
                OperationContext.None,
                cancellationToken);
        }

        // A refusal is InvalidInput with exactly one data-free diagnostic, and no body.
        private static void AssertRefused(OperationResult<ResolvedIncludeBody> result, string code)
        {
            Assert.Equal((OperationOutcome.InvalidInput, null), (result.Outcome, result.Value));
            OperationDiagnostic diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal((code, OperationDiagnosticSeverity.Error), (diagnostic.Code, diagnostic.Severity));
            Assert.DoesNotContain(".bin", diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        }

        private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

        // Files by exact path, each read as a reader of real files would: refused as too large when longer than its
        // offer.
        private sealed class RecordingFiles
        {
            private readonly Dictionary<string, byte[]> _contents = new(StringComparer.Ordinal);

            internal List<(string Path, long MaxBytes)> Reads { get; } = new();

            internal RecordingFiles With(string path, byte[] content)
            {
                _contents[path] = content;
                return this;
            }

            internal Task<ReplayBodyRead> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (Reads)
                {
                    Reads.Add((path, maxBytes));
                }

                return Task.FromResult(!_contents.TryGetValue(path, out byte[] content)
                    ? ReplayBodyRead.Failed(ReplayBodyFile.NotFoundCode)
                    : content.LongLength > maxBytes
                        ? ReplayBodyRead.Failed(ReplayBodyFile.TooLargeCode)
                        : new ReplayBodyRead(content.ToArray(), null));
            }
        }
    }
}
