// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using XMAT.Operations.Replay;
using static XMAT.Tests.Replay.IncludeTestSupport;

namespace XMAT.Tests.Replay
{
    // The <@INCLUDE@> grammar of an explicit expansion (IncludeTemplate): where each token is in the template's UTF-8,
    // the path it names and the files that the template needs; and every other use of the marker, path or text, refused
    // with the number of its token, never its text, before anything could be read.
    public sealed class IncludeTemplateTests
    {
        private const string A = @"C:\data\a.bin";
        private const string B = @"C:\data\b.bin";
        private const long Mebibyte = 1024 * 1024;

        // Paths that name no plain local file by one exact spelling: relative, rooted elsewhere, network, device and
        // stream paths, empty, dot and dot-dot components, names Windows would change or that are devices, and
        // characters that a file name cannot hold. Control characters are in AControlCharacterInAPath_IsRefused.
        public static TheoryData<string> PathsOutsideTheGrammar => new()
        {
            "a.bin",
            @"data\a.bin",
            @"\a.bin",
            @"C:a.bin",
            "C:",
            @"C:\",
            @"1:\a.bin",
            @"\\server\share\a.bin",
            @"\\?\C:\a.bin",
            @"\\.\pipe\a",
            "C:/a.bin",
            @"C:\data/a.bin",
            @"C:\data\\a.bin",
            @"C:\data\.\a.bin",
            @"C:\data\..\a.bin",
            @"C:\data\a.bin\",
            @"C:\data\a.bin.",
            @"C:\data\a.bin ",
            @"C:\data \a.bin",
            @"C:\data.\a.bin",
            @"C:\data\a.bin:stream",
            @"C:\data\a.bin::$DATA",
            @"C:\data\a<b.bin",
            @"C:\data\a>b.bin",
            "C:\\data\\a\"b.bin",
            @"C:\data\a|b.bin",
            @"C:\data\a?b.bin",
            @"C:\CON",
            @"C:\data\nul.txt",
            @"C:\data\Com1.bin",
            @"C:\data\LPT9",
            "C:\\data\\COM\u00b9.bin",
            @"C:\data\CONIN$",
            @"C:\data\conout$.log",
            @"C:\aux\a.bin",
            @"C:\data\prn .txt",
        };

        // Plain local paths, spelled as Windows keeps them.
        public static TheoryData<string> PathsInTheGrammar => new()
        {
            @"C:\a.bin",
            @"z:\x\y z\data.json",
            @"C:\data\console.txt",
            @"C:\data\COM10.bin",
            @"C:\data\LPT0.bin",
            @"C:\data\a..b",
            @"C:\data\.hidden",
            @"C:\data\a b\c d.e f",
            @"C:\~\$x#%&'()+,;=@[]^`{}!.bin",
            "C:\\caf\u00e9\\\u96ea.bin",
            "C:\\data\\gpj.\u202eexe.bin",
            "C:\\data\\\U0001F600.bin",
        };

        // A plain token is replaced by its file's bytes and a base64 token by their Base64; each is found by its UTF-8
        // bytes, and everything else is literal.
        [Fact]
        public void Parse_FindsPlainAndBase64Tokens_ByTheirBytes()
        {
            string first = Token(A);
            string second = Token(B, base64: true);

            IncludeTemplate template = Parsed("x" + first + "yz" + second);

            Assert.Equal(
                new[]
                {
                    new IncludeToken(1, 1, first.Length, A, false),
                    new IncludeToken(2, 3 + first.Length, second.Length, B, true),
                },
                template.Tokens);
            Assert.Equal(new[] { A, B }, template.Files);
            Assert.Equal(3, template.LiteralBytes);
        }

        // Offsets, lengths and literal bytes count UTF-8 bytes, not characters.
        [Fact]
        public void Parse_CountsInTheTemplatesUtf8Bytes()
        {
            const string Named = "C:\\d\\caf\u00e9.bin";
            string token = Token(Named);

            IncludeTemplate template = Parsed("\u20ac" + token + "\u00e9");

            var expected = new IncludeToken(1, 3, Encoding.UTF8.GetByteCount(token), Named, false);
            Assert.Equal(expected, Assert.Single(template.Tokens));
            Assert.Equal(5, template.LiteralBytes);
        }

        // A file that several tokens name, in any case, is one file, listed once where it first appears and as it was
        // first spelled; each token keeps its own spelling.
        [Fact]
        public void Parse_ListsEachFileOnce_IgnoringCase_InFirstAppearanceOrder_AsFirstSpelled()
        {
            IncludeTemplate template = Parsed(
                Token(@"C:\Data\B.bin") + Token(@"C:\data\a.bin") + Token(@"c:\DATA\b.BIN", base64: true));

            Assert.Equal(new[] { @"C:\Data\B.bin", @"C:\data\a.bin" }, template.Files);
            Assert.Equal(
                new[] { @"C:\Data\B.bin", @"C:\data\a.bin", @"c:\DATA\b.BIN" },
                template.Tokens.Select(token => token.Path));
        }

        // In an expansion, every use of the marker, in any case, starts a whole token: anything else is refused, naming
        // the token by its number.
        [Theory]
        [InlineData(@"<@INCLUDE*C:\a.bin*@>", 1)]
        [InlineData(@"<@INCLUDE  *C:\a.bin*@>", 1)]
        [InlineData(@"<@include *C:\a.bin*@>", 1)]
        [InlineData(@"<@Include *C:\a.bin*@>", 1)]
        [InlineData(@"<@INCLUDES *C:\a.bin*@>", 1)]
        [InlineData(@"<@INCLUDE BASE64 *C:\a.bin*@>", 1)]
        [InlineData(@"<@INCLUDE base64*C:\a.bin*@>", 1)]
        [InlineData(@"<@INCLUDE base64  *C:\a.bin*@>", 1)]
        [InlineData(@"<@INCLUDE gzip *C:\a.bin*@>", 1)]
        [InlineData(@"<@INCLUDE *C:\a.bin*>", 1)]
        [InlineData(@"<@INCLUDE *C:\a.bin@>", 1)]
        [InlineData(@"<@INCLUDE *C:\a.bin* @>", 1)]
        [InlineData(@"<@INCLUDE *C:\a.bin*@", 1)]
        [InlineData(@"<@INCLUDE *C:\a*b.bin*@>", 1)]
        [InlineData(@"<@INCLUDE **@>", 1)]
        [InlineData(@"<@INCLUDE *C:\a.bin", 1)]
        [InlineData("<@INCLUDE", 1)]
        [InlineData(@"<@INCLUDE *C:\<@INCLUDE*@>", 1)]
        [InlineData(@"<@INCLUDE *C:\a.bin*@><@INCLUDE *a.bin*@>", 2)]
        [InlineData(@"<@INCLUDE *C:\a.bin*@> and <@iNcLuDe", 2)]
        public void Parse_RefusesEveryOtherUseOfTheMarker(string text, int token)
        {
            IncludeTemplateParse parse = Parse(text);

            Assert.Null(parse.Template);
            Assert.Equal((IncludeCodes.Malformed, token), (parse.Code, parse.TokenOrdinal));
        }

        [Theory]
        [MemberData(nameof(PathsOutsideTheGrammar))]
        public void APathOutsideTheGrammar_IsRefused_AsAPathAndInAToken(string path)
        {
            IncludeTemplateParse parse = Parse("x" + Token(path));

            Assert.False(IncludeTemplate.IsValidPath(path));
            Assert.Equal((null, IncludeCodes.Malformed, 1), (parse.Template, parse.Code, parse.TokenOrdinal));
        }

        [Theory]
        [MemberData(nameof(PathsInTheGrammar))]
        public void APathInTheGrammar_IsATokensPath(string path)
        {
            Assert.True(IncludeTemplate.IsValidPath(path));
            Assert.Equal(path, Assert.Single(Parsed(Token(path, base64: true)).Tokens).Path);
        }

        // A character that is not shown as itself never starts, ends or hides in a path: no control character, C0 or
        // C1, in a folder's name or in the file's.
        [Fact]
        public void AControlCharacterInAPath_IsRefused()
        {
            foreach (char control in "\0\u0001\t\n\r\u001f\u007f\u0080\u0085\u009f")
            {
                foreach (string path in new[] { @"C:\data\a" + control + "b.bin", @"C:\da" + control + @"ta\a.bin" })
                {
                    Assert.False(IncludeTemplate.IsValidPath(path), $"U+{(int)control:X4} at {path.IndexOf(control)}");
                    Assert.Equal(IncludeCodes.Malformed, Parse(Token(path)).Code);
                }
            }
        }

        // A path is at most 260 UTF-16 units, its folder at most 240 and its file name at most 160, as XMAT's guarded
        // reads of local files take them: one more of any of them is refused.
        [Fact]
        public void APathsLengths_AreBoundedExactly()
        {
            string folder = @"C:\" + new string('d', 118) + @"\" + new string('e', 118);
            Assert.Equal(240, folder.Length);

            Assert.True(IncludeTemplate.IsValidPath(folder + @"\" + new string('n', 19)));
            Assert.False(IncludeTemplate.IsValidPath(folder + @"\" + new string('n', 20)));
            Assert.False(IncludeTemplate.IsValidPath(folder + @"f\" + new string('n', 18)));
            Assert.True(IncludeTemplate.IsValidPath(@"C:\d\" + new string('n', 160)));
            Assert.False(IncludeTemplate.IsValidPath(@"C:\d\" + new string('n', 161)));
            string faces = string.Concat(Enumerable.Repeat("\U0001F600", 80));
            Assert.True(IncludeTemplate.IsValidPath(@"C:\d\" + faces));
            Assert.False(IncludeTemplate.IsValidPath(@"C:\d\" + faces + "n"));
            Assert.Equal(260, Assert.Single(Parsed(Token(folder + @"\" + new string('n', 19))).Tokens).Path.Length);
            Assert.Equal(IncludeCodes.Malformed, Parse(Token(folder + @"\" + new string('n', 20))).Code);
        }

        // An expansion reads its template as strict UTF-8, as a whole, before any token: invalid, overlong, surrogate
        // and out-of-range sequences, in a path or anywhere else, are refused as invalid text.
        [Theory]
        [InlineData(new byte[] { 0x61, 0xFF })]
        [InlineData(new byte[] { 0xC3 })]
        [InlineData(new byte[] { 0xC0, 0xAF })]
        [InlineData(new byte[] { 0xED, 0xA0, 0x80 })]
        [InlineData(new byte[] { 0xF4, 0x90, 0x80, 0x80 })]
        public void Parse_RefusesATemplateThatIsNotStrictUtf8(byte[] invalid)
        {
            byte[] after = Encoding.UTF8.GetBytes(Token(A)).Concat(invalid).ToArray();
            byte[] inside = Concat(Encoding.UTF8.GetBytes(@"<@INCLUDE *C:\a"), invalid, "b.bin*@>"u8.ToArray());

            foreach (byte[] template in new[] { after, inside, invalid })
            {
                byte[] utf8 = template;
                IncludeTemplateParse parse = IncludeTemplate.Parse(ref utf8, CancellationToken.None);

                Assert.Equal((null, IncludeCodes.InvalidText, 0), (parse.Template, parse.Code, parse.TokenOrdinal));
            }
        }

        // Text is read as UTF-8 too: a lone surrogate, high or low, anywhere in it, isn't text that UTF-8 can hold.
        [Theory]
        [InlineData(new[] { 'a', '\uD800' })]
        [InlineData(new[] { '\uDC00', 'a' })]
        [InlineData(new[] { '\uD800', 'a', '\uDC00' })]
        public void ParseText_RefusesALoneSurrogate_AsInvalidText(char[] units)
        {
            IncludeTemplateParse parse = IncludeTemplate.Parse(Token(A) + new string(units), CancellationToken.None);

            Assert.Equal((null, IncludeCodes.InvalidText, 0), (parse.Template, parse.Code, parse.TokenOrdinal));
        }

        // A template is at most 64 MiB of UTF-8, apart from what its files add: an array of exactly that is taken as
        // the template's own, uncopied, from its caller, and one of a byte more is refused before it is checked.
        [Fact]
        public void ParseBytes_TakesUpTo64MiB_AsItsOwnArray_WithoutCopyingIt()
        {
            byte[] most = Utf8Bytes(IncludeTemplate.MaxTemplateBytes, Token(A));
            long before = GC.GetAllocatedBytesForCurrentThread();
            IncludeTemplateParse parse = IncludeTemplate.Parse(ref most, CancellationToken.None);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(parse.Succeeded, parse.Code);
            Assert.Null(most);
            Assert.Equal(IncludeTemplate.MaxTemplateBytes, parse.Template.Bytes.Length);
            Assert.True(allocated < Mebibyte, $"Parsing allocated {allocated} bytes: the template was copied.");

            byte[] over = Utf8Bytes(IncludeTemplate.MaxTemplateBytes + 1, Token(A));
            IncludeTemplateParse refused = IncludeTemplate.Parse(ref over, CancellationToken.None);

            Assert.Equal((null, IncludeCodes.TooLarge, 0), (refused.Template, refused.Code, refused.TokenOrdinal));
        }

        // Text is counted as UTF-8 before anything is encoded: a byte over 64 MiB is refused with nothing allocated for
        // it, and exactly 64 MiB is encoded once, into the array that the template keeps.
        [Fact]
        public void ParseText_CountsItsUtf8First_AndEncodesUpTo64MiBOnce()
        {
            string over = Utf8Text(IncludeTemplate.MaxTemplateBytes + 1, Token(A));
            long before = GC.GetAllocatedBytesForCurrentThread();
            IncludeTemplateParse refused = IncludeTemplate.Parse(over, CancellationToken.None);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal((null, IncludeCodes.TooLarge, 0), (refused.Template, refused.Code, refused.TokenOrdinal));
            Assert.True(allocated < Mebibyte, $"Refusing the text allocated {allocated} bytes.");

            string most = Utf8Text(IncludeTemplate.MaxTemplateBytes, Token(A));
            before = GC.GetAllocatedBytesForCurrentThread();
            IncludeTemplateParse parse = IncludeTemplate.Parse(most, CancellationToken.None);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(parse.Succeeded, parse.Code);
            Assert.Equal(IncludeTemplate.MaxTemplateBytes, parse.Template.Bytes.Length);
            Assert.Equal(A, Assert.Single(parse.Template.Tokens).Path);
            Assert.True(
                allocated < IncludeTemplate.MaxTemplateBytes + Mebibyte,
                $"Parsing allocated {allocated} bytes: the text was encoded more than once.");
        }

        // An expansion asked for where there is nothing to expand is refused, not sent as it is.
        [Theory]
        [InlineData("")]
        [InlineData("plain text")]
        [InlineData(@"<@ INCLUDE *C:\a.bin*@>")]
        [InlineData(@"@INCLUDE *C:\a.bin*@>")]
        [InlineData(@"<@INCLUD *C:\a.bin*@>")]
        [InlineData("<@INCLUSION>")]
        public void Parse_RefusesATemplateWithoutTokens(string text)
        {
            IncludeTemplateParse parse = Parse(text);

            Assert.Equal((null, IncludeCodes.NoTokens, 0), (parse.Template, parse.Code, parse.TokenOrdinal));
        }

        // A template holds at most 128 tokens and names at most 16 files: the token over either limit is named.
        [Fact]
        public void Parse_TakesAtMost128TokensAnd16Files()
        {
            static string Files(int count) =>
                string.Concat(Enumerable.Range(1, count).Select(index => Token($@"C:\data\f{index}.bin")));

            string most = string.Concat(Enumerable.Repeat(Token(A), 128));
            Assert.Equal(IncludeTemplate.MaxTokens, Parsed(most).Tokens.Length);
            IncludeTemplateParse tokens = Parse(most + Token(A));
            Assert.Equal((IncludeCodes.TooMany, 129), (tokens.Code, tokens.TokenOrdinal));

            IncludeTemplate sixteen = Parsed(Files(16) + Token(@"C:\DATA\F1.BIN"));
            Assert.Equal((IncludeTemplate.MaxFiles, 17), (sixteen.Files.Length, sixteen.Tokens.Length));
            IncludeTemplateParse files = Parse(Files(17));
            Assert.Equal((IncludeCodes.TooMany, 17), (files.Code, files.TokenOrdinal));
        }

        [Fact]
        public void Parse_StopsWhenCancelled()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            byte[] utf8 = Encoding.UTF8.GetBytes(Token(A));

            Assert.ThrowsAny<OperationCanceledException>(() => IncludeTemplate.Parse(ref utf8, cancellation.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => IncludeTemplate.Parse(Token(A), cancellation.Token));
        }

        private static IncludeTemplateParse Parse(string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            return IncludeTemplate.Parse(ref utf8, CancellationToken.None);
        }

        private static IncludeTemplate Parsed(string text)
        {
            IncludeTemplateParse parse = Parse(text);
            Assert.True(parse.Succeeded, parse.Code);
            return parse.Template;
        }
    }
}
