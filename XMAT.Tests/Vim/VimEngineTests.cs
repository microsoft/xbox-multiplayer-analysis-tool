// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT.Tests
{
    public class VimEngineTests
    {
        // Rows of the recorded Vim results whose text has more than one line, which is where line breaks matter.
        public static TheoryData<string, string, string, string> MultiLineCases
        {
            get
            {
                TheoryData<string, string, string, string> data = new();
                foreach (object[] row in VimOracleCases.All)
                {
                    string before = (string)row[1];
                    if (before.Contains('\n'))
                    {
                        data.Add((string)row[0], before, (string)row[2], (string)row[3]);
                    }
                }

                return data;
            }
        }

        // Real Vim is the specification of the commands: each row was recorded from it (see VimEngineCases.cs), and the
        // engine must give the same text and the same caret.
        [Theory]
        [MemberData(nameof(VimOracleCases.All), MemberType = typeof(VimOracleCases))]
        public void Commands_GiveWhatVimGives(string name, string before, string keys, string after)
        {
            using VimSession session = new(before);
            session.Keys(keys).Finish();
            Assert.True(after == session.Marked, $"{name}: {keys} on [{before}] gives [{session.Marked}], Vim gives [{after}]");
        }

        // The same rows in a document whose lines end in CR LF, which the editor keeps as one line break.
        [Theory]
        [MemberData(nameof(MultiLineCases))]
        public void Commands_GiveWhatVimGives_WithCrLfLineBreaks(string name, string before, string keys, string after)
        {
            using VimSession session = new(before, "\r\n");
            session.Keys(keys).Finish();
            string actual = session.Marked.Replace("\r\n", "\n");
            Assert.True(after == actual, $"{name}: {keys} on [{before}] gives [{actual}], Vim gives [{after}]");
        }

        [Theory]
        [InlineData("a|b\ncd", "ox<Esc>", "ab\r\nx\r\ncd")]
        [InlineData("a|b\ncd", "Ox<Esc>", "x\r\nab\r\ncd")]
        [InlineData("a|b\ncd", "J", "ab cd")]
        [InlineData("a|b\ncd", "yyp", "ab\r\nab\r\ncd")]
        [InlineData("ab\n|cd", "yyp", "ab\r\ncd\r\ncd")]
        [InlineData("ab\n|cd", "yyP", "ab\r\ncd\r\ncd")]
        [InlineData("a|b\ncd", "dd", "cd")]
        [InlineData("ab\n|cd", "dd", "ab")]
        [InlineData("a|b\ncd", "Vjd", "")]
        [InlineData("a|b\ncd", "d$", "a\r\ncd")]
        [InlineData("a|b\ncd", "ccx<Esc>", "x\r\ncd")]
        [InlineData("a|b\ncd", "Vj>", "    ab\r\n    cd")]
        public void CrLfDocument_KeepsItsLineBreaks(string before, string keys, string text)
        {
            using VimSession session = new(before, "\r\n");
            session.Keys(keys).Finish();
            Assert.Equal(text, session.Document.Text);
        }

        [Fact]
        public void CrLfDocument_NeverPutsTheCaretBetweenTheTwoCharactersOfALineBreak()
        {
            using VimSession session = new("|ab\ncd", "\r\n");

            session.Keys("$");
            Assert.Equal(1, session.Engine.CaretOffset);

            session.Keys("l");
            Assert.Equal(1, session.Engine.CaretOffset);

            session.Keys("j$k$");
            Assert.Equal(1, session.Engine.CaretOffset);

            session.MoveCaret(0).Keys("v$");
            session.Engine.GetSelection(out int start, out int length);
            Assert.Equal((0, 4), (start, length));
        }

        [Fact]
        public void ADocumentWithNoLineBreakYetGetsTheEnginesNewLine()
        {
            using VimSession lf = new("|ab");
            lf.Keys("ox<Esc>");
            Assert.Equal("ab\nx", lf.Document.Text);

            using VimSession crlf = new("|ab", "\r\n");
            crlf.Keys("ox<Esc>");
            Assert.Equal("ab\r\nx", crlf.Document.Text);
        }

        [Fact]
        public void ModeChanged_IsRaisedForEachChangeOfMode()
        {
            using VimSession session = new("|abc");
            List<VimMode> modes = new();
            session.Engine.ModeChanged += (_, _) => modes.Add(session.Engine.Mode);

            session.Keys("i<Esc>vV<Esc>v").Finish();

            Assert.Equal(
                new[] { VimMode.Insert, VimMode.Normal, VimMode.Visual, VimMode.VisualLine, VimMode.Normal, VimMode.Visual, VimMode.Normal },
                modes);
        }

        [Fact]
        public void ModeChanged_IsNotRaisedByCommandsThatStayInNormalMode()
        {
            using VimSession session = new("|abc def\nghi");
            int raised = 0;
            session.Engine.ModeChanged += (_, _) => raised++;

            session.Keys("3lxwjddk");

            Assert.Equal(0, raised);
        }

        [Fact]
        public void HandleText_TakesTheTextInNormalAndVisualModeAndLeavesItToTheEditorInInsertMode()
        {
            using VimSession session = new("|abc");

            Assert.True(session.Engine.HandleText("Q"));
            Assert.True(session.Engine.HandleText("v"));
            Assert.True(session.Engine.HandleText("Q"));
            Assert.Equal(VimMode.Visual, session.Engine.Mode);

            session.Keys("<Esc>i");
            Assert.False(session.Engine.HandleText("x"));
            Assert.Equal("abc", session.Document.Text);
        }

        [Fact]
        public void HandleText_ReturnsFalseWhenThereIsNoText()
        {
            using VimSession session = new("|abc");

            Assert.False(session.Engine.HandleText(string.Empty));
            Assert.False(session.Engine.HandleText(null));
        }

        // Ctrl+letter chords can arrive as control characters: they are swallowed, and none of them is a command.
        [Theory]
        [InlineData("\u0012")]
        [InlineData("\u007f")]
        [InlineData("\u001b")]
        [InlineData("\b")]
        [InlineData("\r")]
        public void HandleText_TakesControlCharactersWithoutRunningThem(string text)
        {
            using VimSession session = new("a|bc\ndef");

            Assert.True(session.Engine.HandleText(text));
            Assert.Equal("abc\ndef", session.Document.Text);
            Assert.Equal(1, session.Engine.CaretOffset);
            Assert.Equal(VimMode.Normal, session.Engine.Mode);
            Assert.Equal(0, session.UndoSteps());
        }

        [Fact]
        public void HandleKey_LeavesTheEditingKeysToTheEditorInInsertMode()
        {
            using VimSession session = new("|abc");
            session.Keys("i");

            Assert.False(session.Engine.HandleKey(VimKey.Enter));
            Assert.False(session.Engine.HandleKey(VimKey.Backspace));
            Assert.False(session.Engine.HandleKey(VimKey.Delete));
            Assert.False(session.Engine.HandleKey(VimKey.Tab));
            Assert.True(session.Engine.HandleKey(VimKey.Escape));
            Assert.Equal(VimMode.Normal, session.Engine.Mode);
        }

        [Theory]
        [InlineData("")]
        [InlineData("v")]
        [InlineData("V")]
        public void HandleKey_TakesEveryKeyInNormalAndVisualMode(string enter)
        {
            foreach (VimKey key in Enum.GetValues<VimKey>())
            {
                using VimSession session = new("a|bc\ndef");
                session.Keys(enter);

                Assert.True(session.Engine.HandleKey(key), $"{enter} {key}");
            }
        }

        [Fact]
        public void NormalModeDeleteDeletesACharacterAndTabDoesNothing()
        {
            using VimSession session = new("a|bc");

            session.Keys("<Tab>");
            Assert.Equal("a|bc", session.Marked);

            session.Keys("<Del>");
            Assert.Equal("a|c", session.Marked);
        }

        [Fact]
        public void NormalModeDeleteTakesBackTheLastDigitOfACount_AndEnterMovesDown()
        {
            using VimSession session = new("|abcdef\nxyz");

            session.Keys("32<Del><Del>l");
            Assert.Equal("a|bcdef\nxyz", session.Marked);

            session.Keys("3<Del>x");
            Assert.Equal("a|cdef\nxyz", session.Marked);

            session.Keys("<CR>");
            Assert.Equal("acdef\n|xyz", session.Marked);
        }

        // Selecting with the mouse starts Visual mode: either end can be the anchor, and the caret's character is selected.
        [Theory]
        [InlineData(2, 4)]
        [InlineData(4, 2)]
        public void BeginVisual_SelectsFromTheAnchorThroughTheCharacterTheCaretIsOn(int anchor, int caret)
        {
            using VimSession session = new("abcdef");
            session.Select(anchor, caret);

            session.Engine.GetSelection(out int start, out int length);
            Assert.Equal((2, 3), (start, length));
            Assert.Equal(VimMode.Visual, session.Engine.Mode);

            session.Keys("d");
            Assert.Equal("ab|f", session.Marked);
        }

        // A selection that ends after an emoji ends on the second half of its surrogate pair; the character is the pair.
        [Fact]
        public void BeginVisual_MovesACaretInTheMiddleOfAnEmojiToTheStartOfIt()
        {
            using VimSession session = new("a\U0001F600b");
            session.Select(0, 2);

            Assert.Equal(1, session.Engine.CaretOffset);
            session.Keys("d");
            Assert.Equal("|b", session.Marked);
        }

        [Fact]
        public void BeginVisual_MovesAnAnchorInTheMiddleOfAnEmojiToTheStartOfIt()
        {
            using VimSession session = new("a\U0001F600b");
            session.Select(2, 0);

            session.Keys("lld");
            Assert.Equal("|a", session.Marked);
        }

        [Fact]
        public void GetSelection_ReachesTheLineBreakWhenTheSelectionEndsOnIt_AndLinewiseCoversWholeLines()
        {
            using VimSession charwise = new("|abc\ndef");
            charwise.Keys("v$");
            charwise.Engine.GetSelection(out int start, out int length);
            Assert.Equal((0, 4), (start, length));

            using VimSession linewise = new("a\nb|c\nd");
            linewise.Keys("V");
            linewise.Engine.GetSelection(out start, out length);
            Assert.Equal((2, 3), (start, length));

            linewise.Keys("j");
            linewise.Engine.GetSelection(out start, out length);
            Assert.Equal((2, 4), (start, length));
        }

        [Fact]
        public void GetSelection_IsEmptyAtTheCaretOutsideVisualMode()
        {
            using VimSession session = new("ab|c");

            session.Engine.GetSelection(out int start, out int length);

            Assert.Equal((2, 0), (start, length));
        }

        [Fact]
        public void Escape_StepsTheCaretBackFromInsertMode_ButNotPastTheStartOfALine()
        {
            using VimSession session = new("ab|c\nd");

            session.Keys("ixy<Esc>");
            Assert.Equal("abx|yc\nd", session.Marked);

            session.Keys("jI<Esc>");
            Assert.Equal("abxyc\n|d", session.Marked);
        }

        [Fact]
        public void LeavingVisualModeWithVKeepsTheColumnPastTheEndOfALine_WhileEscReadsItAgain()
        {
            using VimSession toggled = new("|ab\ncdefgh");
            toggled.Keys("vllvj");
            Assert.Equal("ab\ncd|efgh", toggled.Marked);

            using VimSession escaped = new("|ab\ncdefgh");
            escaped.Keys("vll<Esc>j");
            Assert.Equal("ab\nc|defgh", escaped.Marked);
        }

        [Fact]
        public void NothingToUndoStillReadsTheWantedColumnAgainFromTheCaret()
        {
            using VimSession session = new("|ab\ncdef");

            session.Keys("$uj");

            Assert.Equal("ab\nc|def", session.Marked);
        }

        [Fact]
        public void RedoPutsTheCaretOnTheLastLineAtItsFirstNonBlank_WhenTheLinesItWasOnAreGone()
        {
            using VimSession session = new("  a\n  |b\n  c");

            session.Keys("dGu<C-r>");

            Assert.Equal("  |a", session.Marked);
        }

        [Fact]
        public void IndentWidth_IsHowFarOneShiftMoves_AndStaysWithinLimits()
        {
            using VimSession session = new("|abc");
            session.Engine.IndentWidth = 2;

            session.Keys("V>");
            Assert.Equal("  abc", session.Document.Text);

            session.Engine.IndentWidth = 0;
            Assert.Equal(1, session.Engine.IndentWidth);

            session.Engine.IndentWidth = 1000;
            Assert.Equal(64, session.Engine.IndentWidth);
        }

        [Fact]
        public void SurrogatePairs_AreOneCharacter()
        {
            using VimSession session = new("|a\U0001F600b");

            session.Keys("l");
            Assert.Equal("a|\U0001F600b", session.Marked);

            session.Keys("l");
            Assert.Equal("a\U0001F600|b", session.Marked);

            session.Keys("hx");
            Assert.Equal("a|b", session.Marked);

            using VimSession atTheEnd = new("|a\U0001F600");
            atTheEnd.Keys("$");
            Assert.Equal("a|\U0001F600", atTheEnd.Marked);
        }
    }
}
