// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text;
using ICSharpCode.AvalonEdit.Document;

namespace XMAT.Tests
{
    public class VimEngineSafetyTests
    {
        private const string ReadOnlyText = "  a|bc def\n  ghi\n  jkl";

        // The commands that change text. Each follows a yank, so that p and P have something to put.
        [Theory]
        [InlineData("x")]
        [InlineData("3x")]
        [InlineData("<Del>")]
        [InlineData("dd")]
        [InlineData("dw")]
        [InlineData("D")]
        [InlineData("cc")]
        [InlineData("cwfoo<Esc>")]
        [InlineData("C")]
        [InlineData("p")]
        [InlineData("P")]
        [InlineData("J")]
        [InlineData("o")]
        [InlineData("Ofoo<Esc>")]
        [InlineData("ifoo<Esc>")]
        [InlineData("afoo<Esc>")]
        [InlineData("Ifoo<Esc>")]
        [InlineData("Afoo<Esc>")]
        [InlineData("vld")]
        [InlineData("vlx")]
        [InlineData("vlc")]
        [InlineData("Vd")]
        [InlineData("Vj>")]
        [InlineData("Vj<")]
        public void ReadOnly_RefusesEveryChange(string keys)
        {
            string original = ReadOnlyText.Replace("|", string.Empty);

            using VimSession readOnly = new(ReadOnlyText, readOnly: true);
            readOnly.Keys("yl" + keys).Finish();
            Assert.Equal(original, readOnly.Document.Text);
            Assert.Equal(VimMode.Normal, readOnly.Engine.Mode);
            Assert.Equal(0, readOnly.UndoSteps());

            using VimSession editable = new(ReadOnlyText);
            editable.Keys("yl" + keys).Finish();
            Assert.NotEqual(original, editable.Document.Text);
        }

        [Fact]
        public void ReadOnly_StillAllowsMovingSelectingAndYanking_AndWhatWasYankedCanBePutOnceTheEditorIsEditable()
        {
            using VimSession session = new("|abc", readOnly: true);

            session.Keys("lh$0wbeGgg");
            Assert.Equal(VimMode.Normal, session.Engine.Mode);

            session.Keys("vl");
            Assert.Equal(VimMode.Visual, session.Engine.Mode);

            session.Keys("y");
            Assert.Equal(VimMode.Normal, session.Engine.Mode);
            Assert.Equal("abc", session.Document.Text);

            session.Keys("P");
            Assert.Equal("abc", session.Document.Text);

            session.ReadOnly = false;
            session.Keys("P");
            Assert.Equal("ababc", session.Document.Text);
        }

        [Fact]
        public void ReadOnly_RefusesUndoAndRedo()
        {
            using VimSession session = new("|abc");
            session.Keys("x");

            session.ReadOnly = true;
            session.Keys("u");
            Assert.Equal("bc", session.Document.Text);

            session.ReadOnly = false;
            session.Keys("u");
            Assert.Equal("abc", session.Document.Text);

            session.ReadOnly = true;
            session.Keys("<C-r>");
            Assert.Equal("abc", session.Document.Text);
        }

        // Commands this editor does not have must do nothing, and must not let the characters they would have read run as
        // commands: "rz" must not leave "z" to be typed, ":wq" must not run w and q.
        [Theory]
        [InlineData("rz")]
        [InlineData("fc")]
        [InlineData("dfc")]
        [InlineData("tc")]
        [InlineData("mz")]
        [InlineData("qa")]
        [InlineData("@a")]
        [InlineData("'a")]
        [InlineData("diw")]
        [InlineData("ciw")]
        [InlineData("dip")]
        [InlineData("cip")]
        [InlineData("viw")]
        [InlineData(">>")]
        [InlineData("<<")]
        [InlineData("==")]
        [InlineData(">ip")]
        [InlineData("gUiw")]
        [InlineData("gUU")]
        [InlineData("gUgU")]
        [InlineData("guu")]
        [InlineData("g~~")]
        [InlineData("g?g?")]
        [InlineData("g??")]
        [InlineData("gqq")]
        [InlineData("gqgq")]
        [InlineData("2gqq")]
        [InlineData("gww")]
        [InlineData("g@@")]
        [InlineData("=ap")]
        [InlineData("!!")]
        [InlineData(":wq<CR>")]
        [InlineData(":wq<Esc>")]
        [InlineData(":%s/a/b/g<CR>")]
        [InlineData("/foo<CR>")]
        [InlineData("?foo<CR>")]
        [InlineData("/foo<Esc>")]
        [InlineData("d/foo<CR>")]
        [InlineData("sfoo<Esc>")]
        [InlineData("Sfoo<Esc>")]
        [InlineData("Rfoo<Esc>")]
        [InlineData("gifoo<Esc>")]
        [InlineData("gIfoo<Esc>")]
        [InlineData("gRfoo<Esc>")]
        [InlineData("gz")]
        [InlineData("zz")]
        [InlineData("ZZ")]
        public void AnUnsupportedCommandDoesNothingAndTakesWhatItReadsWithIt(string keys)
        {
            using VimSession expected = new("foo |bar baz\nqux");
            expected.Keys("x");

            using VimSession session = new("foo |bar baz\nqux");
            session.Keys(keys + "x");

            Assert.Equal(expected.Marked, session.Marked);
            Assert.Equal(VimMode.Normal, session.Engine.Mode);
            Assert.Equal(1, session.UndoSteps());
        }

        [Fact]
        public void TextTypedAfterACommandLineKeyIsIgnoredUpToEnterOrEscape_AndEnterDoesNotEndTheTextOfS()
        {
            using VimSession session = new("foo |bar");

            session.Keys(":xx<CR>");
            session.Keys("x");
            Assert.Equal("foo |ar", session.Marked);

            session.Keys("sxx<CR>xx");
            session.Keys("<Esc>x");
            Assert.Equal("foo |r", session.Marked);
        }

        [Fact]
        public void TheDocumentCaretMovingEndsTheIgnoredText()
        {
            using VimSession session = new("|abc def");
            session.Keys(":x");

            session.MoveCaret(4);
            session.Keys("x");

            Assert.Equal("abc |ef", session.Marked);
        }

        // In Vim ":" in Visual mode is an operator: it ends Visual mode, with the caret at the start of what was selected,
        // before it reads the command line.
        [Fact]
        public void ColonInVisualModeEndsVisualModeAtTheStartOfTheSelection()
        {
            using VimSession forward = new("a|bcdef");
            forward.Keys("vll:");
            Assert.Equal(VimMode.Normal, forward.Engine.Mode);
            Assert.Equal(1, forward.Engine.CaretOffset);

            using VimSession backward = new("abcd|ef");
            backward.Keys("vhh:");
            Assert.Equal(VimMode.Normal, backward.Engine.Mode);
            Assert.Equal(2, backward.Engine.CaretOffset);

            forward.Keys("wq<CR>x");
            Assert.Equal("a|cdef", forward.Marked);
        }

        [Fact]
        public void ColonInVisualLineModeEndsItAtTheStartOfTheFirstLine()
        {
            using VimSession session = new("foo\nb|ar\nbaz");

            session.Keys("Vj:");

            Assert.Equal(VimMode.Normal, session.Engine.Mode);
            Assert.Equal(4, session.Engine.CaretOffset);

            session.Keys("<Esc>x");
            Assert.Equal("foo\n|ar\nbaz", session.Marked);
        }

        // A search keeps Visual mode in Vim.
        [Theory]
        [InlineData("/")]
        [InlineData("?")]
        public void ASearchInVisualModeKeepsVisualMode(string search)
        {
            using VimSession session = new("|abc def");
            session.Keys("vl" + search + "xyz");

            Assert.Equal(VimMode.Visual, session.Engine.Mode);

            session.Keys("<Esc>");
            Assert.Equal(VimMode.Visual, session.Engine.Mode);

            session.Keys("<Esc>");
            Assert.Equal(VimMode.Normal, session.Engine.Mode);
            Assert.Equal("abc def", session.Document.Text);
        }

        [Fact]
        public void ChangingTheDocumentTheEngineIsOn_StartsOverInNormalMode_AndTheOldDocumentNoLongerMatters()
        {
            using VimSession session = new("|one\ntwo");
            session.Keys("v");
            TextDocument other = new("three\nfour");

            session.Engine.Document = other;

            Assert.Equal(VimMode.Normal, session.Engine.Mode);
            session.Engine.HandleText("d");
            session.Document.Insert(0, "zzz");
            session.Engine.HandleText("d");
            Assert.Equal("four", other.Text);
            Assert.Equal("zzzone\ntwo", session.Document.Text);
        }

        [Fact]
        public void AChangeToTheTextThatTheEngineDidNotMakeEndsVisualModeAndForgetsAHalfTypedCommand()
        {
            using VimSession visual = new("|abc");
            visual.Keys("v");

            visual.Document.Insert(0, "x");

            Assert.Equal(VimMode.Normal, visual.Engine.Mode);

            using VimSession counted = new("|abcdef");
            counted.Keys("3");

            counted.Document.Insert(0, "-");
            counted.Keys("x");

            Assert.Equal("abcdef", counted.Document.Text);
        }

        [Fact]
        public void AChangeToTheTextThatLeavesTheCaretPastTheLastCharacterBringsItBackInNormalMode()
        {
            using VimSession session = new("|abcdef");
            session.Keys("$");
            Assert.Equal(5, session.Engine.CaretOffset);

            session.Document.Text = "abc";

            Assert.Equal(2, session.Engine.CaretOffset);
        }

        [Fact]
        public void ClickingMovesTheCaret_ClampsItInNormalMode_AndResetsTheColumnTheCaretWants()
        {
            using VimSession clamped = new("|abc");
            clamped.Engine.CaretOffset = 3;
            Assert.Equal(2, clamped.Engine.CaretOffset);

            using VimSession wanted = new("|abcdef\nabc\nabcdef");
            wanted.Keys("$");
            wanted.MoveCaret(2);
            wanted.Keys("jj");
            Assert.Equal("abcdef\nabc\nab|cdef", wanted.Marked);
        }

        [Fact]
        public void ClickingDropsACommandThatWasHalfTyped_ButSettingTheSameOffsetDoesNot()
        {
            using VimSession session = new("|abc def ghi");
            session.Keys("2d");

            session.Engine.CaretOffset = 0;
            session.Keys("w");
            Assert.Equal("|ghi", session.Marked);

            using VimSession clicked = new("|abc def ghi");
            clicked.Keys("2d");
            clicked.MoveCaret(4);
            clicked.Keys("w");
            Assert.Equal("abc def |ghi", clicked.Marked);
        }

        [Fact]
        public void AnEngineThatWasDisposedIsNotKeptAliveByItsDocument()
        {
            TextDocument document = new("abc def");

            WeakReference engine = UseAndDispose(document);
            GcTestSupport.ForceCollection();

            Assert.False(engine.IsAlive);
            Assert.True(document.UndoStack.CanUndo);
            GC.KeepAlive(document);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference UseAndDispose(TextDocument document)
        {
            VimEngine engine = new(document, null);
            engine.HandleText("x");
            WeakReference weak = new(engine);
            engine.Dispose();
            return weak;
        }

        // A count is capped, and a paste that would make a huge text is refused instead of running out of memory.
        [Fact]
        public void HugeCountsAreCapped_AndAHugePasteIsRefused()
        {
            using VimSession session = new("|a");
            session.Keys("yl99999999p");
            Assert.Equal("a", session.Document.Text);

            session.Keys("p");
            Assert.Equal("aa", session.Document.Text);

            using VimSession counts = new("|abc\ndef");
            counts.Keys("99999999999x99999999999999dd");
            Assert.Equal(string.Empty, counts.Document.Text);
        }

        [Theory]
        [InlineData("99dd", "")]
        [InlineData("99j", "abc\ndef\n|ghi")]
        [InlineData("99G", "abc\ndef\n|ghi")]
        [InlineData("99w", "abc\ndef\ngh|i")]
        [InlineData("99l", "ab|c\ndef\nghi")]
        [InlineData("99k", "|abc\ndef\nghi")]
        [InlineData("99h", "|abc\ndef\nghi")]
        [InlineData("99b", "|abc\ndef\nghi")]
        [InlineData("99e", "abc\ndef\ngh|i")]
        [InlineData("99x", "|\ndef\nghi")]
        [InlineData("99J", "abc def ghi")]
        [InlineData("99>", "|abc\ndef\nghi")]
        public void CountsPastTheEndOfTheTextStopAtTheEnd(string keys, string expected)
        {
            using VimSession session = new("|abc\ndef\nghi");

            session.Keys(keys);

            if (expected.Contains('|'))
            {
                Assert.Equal(expected, session.Marked);
            }
            else
            {
                Assert.Equal(expected, session.Document.Text);
            }
        }

        [Theory]
        [InlineData("x")]
        [InlineData("dd")]
        [InlineData("D")]
        [InlineData("C<Esc>")]
        [InlineData("cc<Esc>")]
        [InlineData("J")]
        [InlineData("p")]
        [InlineData("P")]
        [InlineData("yyp")]
        [InlineData("yyP")]
        [InlineData("u")]
        [InlineData("<C-r>")]
        [InlineData("o<Esc>")]
        [InlineData("O<Esc>")]
        [InlineData("i<Esc>")]
        [InlineData("a<Esc>")]
        [InlineData("I<Esc>")]
        [InlineData("A<Esc>")]
        [InlineData("vd")]
        [InlineData("Vd")]
        [InlineData("Vj>")]
        [InlineData("V<")]
        [InlineData("dw")]
        [InlineData("dG")]
        [InlineData("dgg")]
        [InlineData("d$")]
        [InlineData("d0")]
        [InlineData("cw<Esc>")]
        [InlineData("yw")]
        [InlineData("j")]
        [InlineData("k")]
        [InlineData("w")]
        [InlineData("b")]
        [InlineData("e")]
        [InlineData("<CR>")]
        [InlineData("<BS>")]
        [InlineData("<Del>")]
        [InlineData(" ")]
        public void AnEmptyDocumentTakesEveryCommand(string keys)
        {
            using VimSession session = new(string.Empty);

            session.Keys(keys).Finish();

            Assert.InRange(session.Engine.CaretOffset, 0, session.Document.TextLength);
            Assert.Equal(VimMode.Normal, session.Engine.Mode);
        }

        // Many keys in no order that makes sense, from a fixed seed. Whatever is typed, the caret must stay on a character
        // (or on the last position of an empty line), and undoing every step must give back the original text, and redoing
        // them the text it ended with.
        [Theory]
        [InlineData(1, "\n")]
        [InlineData(2, "\n")]
        [InlineData(3, "\n")]
        [InlineData(4, "\r\n")]
        [InlineData(5, "\r\n")]
        public void RandomKeys_KeepTheCaretAndTheUndoHistoryConsistent(int seed, string newLine)
        {
            string[] documents =
            {
                string.Empty,
                "a",
                "foo bar\nbaz",
                "  indented\n\n    more\nlast",
                "x\U0001F600y\n\nz\n",
            };
            string[] tokens =
            {
                "h", "j", "k", "l", "w", "b", "e", "0", "^", "$", "G", "gg", "x", "dd", "cc", "yy", "D", "C", "p", "P", "u", "J",
                "i", "a", "I", "A", "o", "O", "v", "V", "d", "c", "y", "<", ">", "1", "2", "3", "9", "w", "e", "b", "h", "l",
                "j", "k", "x", "d", "c", "y", "p", "u", "<Esc>", "<Esc>", "<CR>", "<BS>", "<Del>", "<Tab>", "<C-r>", " ", "a", "b",
                "\u00e9", ":", "/", "?", "s", "S", "R", "r", "f", "t", "m", "q", "\U0001F600", "z", "g",
            };
            Random random = new(seed);
            StringBuilder pressed = new();

            foreach (string marked in documents)
            {
                for (int round = 0; round < 60; round++)
                {
                    pressed.Clear();
                    using VimSession session = new("|" + marked, newLine);
                    string original = session.Document.Text;
                    for (int i = 0; i < 40; i++)
                    {
                        string token = tokens[random.Next(tokens.Length)];
                        pressed.Append(token);
                        session.Keys(token);
                        AssertCaretIsSound(session, $"{marked.Replace("\n", "\\n")} + {pressed}");
                    }

                    session.Finish();
                    string final = session.Document.Text;
                    int steps = session.UndoSteps();
                    string context = $"{marked.Replace("\n", "\\n")} + {pressed}";
                    Assert.True(original == session.Document.Text, "undoing everything gives back the text: " + context);
                    for (int i = 0; i < steps; i++)
                    {
                        session.Document.UndoStack.Redo();
                    }

                    Assert.True(final == session.Document.Text, "redoing everything gives the final text: " + context);
                }
            }
        }

        private static void AssertCaretIsSound(VimSession session, string context)
        {
            TextDocument document = session.Document;
            int caret = session.Engine.CaretOffset;
            Assert.True(caret >= 0 && caret <= document.TextLength, "the caret is inside the text: " + context);
            if (caret > 0 && caret < document.TextLength)
            {
                bool insideLineBreak = document.GetCharAt(caret - 1) == '\r' && document.GetCharAt(caret) == '\n';
                bool insidePair = char.IsHighSurrogate(document.GetCharAt(caret - 1)) && char.IsLowSurrogate(document.GetCharAt(caret));
                Assert.True(!insideLineBreak, "the caret is not between CR and LF: " + context);
                Assert.True(!insidePair, "the caret is not inside a surrogate pair: " + context);
            }

            if (session.Engine.Mode == VimMode.Normal)
            {
                DocumentLine line = document.GetLineByOffset(caret);
                Assert.True(caret < line.EndOffset || line.Length == 0, "Normal mode is not past the last character: " + context);
            }
        }
    }
}
