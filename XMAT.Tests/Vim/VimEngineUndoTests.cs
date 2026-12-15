// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT.Tests
{
    public class VimEngineUndoTests
    {
        // AvalonEdit makes one undo step for every typed character. Vim makes one for each command, and one for the whole
        // of an Insert-mode session together with the command that began it.
        [Theory]
        [InlineData("|abc", "xx", 2)]
        [InlineData("|abcdef", "3x", 1)]
        [InlineData("|a\nb", "ddp", 2)]
        [InlineData("|a\nb", "J", 1)]
        [InlineData("|a\nb", "Vj>", 1)]
        [InlineData("|ab", "ohi<Esc>", 1)]
        [InlineData("|ab cd", "cwfoo<Esc>", 1)]
        [InlineData("|ab", "ihello<Esc>", 1)]
        [InlineData("|ab", "ia<Esc>ib<Esc>", 2)]
        [InlineData("|ab", "Ahi<BS>X<Esc>", 1)]
        [InlineData("|ab", "ia<CR>b<BS>c<Esc>", 1)]
        [InlineData("|ab", "ia<Tab>b<Del><Esc>", 1)]
        [InlineData("  ab|c", "o<Esc>", 1)]
        [InlineData("a\n  |\nb", "ccx<Esc>", 1)]
        public void EveryChangeIsOneUndoStep(string before, string keys, int steps)
        {
            using VimSession session = new(before);

            session.Keys(keys).Finish();

            Assert.Equal(steps, session.UndoSteps());
        }

        // Vim records an invisible undo step for some of these. Here a command that changes nothing leaves no step, so that
        // the first u does not appear to do nothing.
        [Theory]
        [InlineData("a\n|\nb", "x")]
        [InlineData("a\n|\nb", "D")]
        [InlineData("|abc", "V<")]
        [InlineData("a\n|b", "3J")]
        [InlineData("|abc", "p")]
        [InlineData("|abc", "P")]
        [InlineData("|abc", "i<Esc>")]
        [InlineData("|abc", "A<Esc>")]
        [InlineData("|abc", "yl")]
        [InlineData("|abc", "3l2hvly")]
        [InlineData("|abc", "u<C-r>")]
        public void ACommandThatChangesNothingMakesNoUndoStep(string before, string keys)
        {
            using VimSession session = new(before);

            session.Keys(keys).Finish();

            Assert.Equal(0, session.UndoSteps());
        }

        [Fact]
        public void InsertModeTypingAfterAMovementOfTheCaretIsANewUndoStep()
        {
            using VimSession session = new("|ab");

            session.Keys("ia").MoveCaret(0).Keys("b<Esc>");

            Assert.Equal("baab", session.Document.Text);
            Assert.Equal(2, session.UndoSteps());
        }

        [Fact]
        public void InsertContinuesUndo_IsTrueOnlyWhileTheTypedTextBelongsToTheCommandThatBeganInsertMode()
        {
            using VimSession session = new("|ab cd");

            session.Keys("i");
            Assert.False(session.Engine.InsertContinuesUndo);

            session.Keys("<Esc>cw");
            Assert.True(session.Engine.InsertContinuesUndo);

            session.Keys("<Esc>");
            Assert.False(session.Engine.InsertContinuesUndo);

            session.Keys("o");
            Assert.True(session.Engine.InsertContinuesUndo);

            session.Keys("x");
            Assert.True(session.Engine.InsertContinuesUndo);
        }

        [Fact]
        public void AChangeTheEngineWasNotToldAboutEndsTheRunOfTypingThatJoinsOneUndoStep()
        {
            using VimSession session = new("|ab");
            session.Keys("o");
            Assert.True(session.Engine.InsertContinuesUndo);

            session.Document.Insert(0, "z");

            Assert.False(session.Engine.InsertContinuesUndo);
        }

        [Fact]
        public void AStockUndoOfAnInsertSessionUndoesAllOfIt()
        {
            using VimSession session = new("|ab");
            session.Keys("ihello");

            session.StockUndo();

            Assert.Equal("ab", session.Document.Text);
            Assert.False(session.Document.UndoStack.CanUndo);

            session.Document.UndoStack.Redo();
            Assert.Equal("helloab", session.Document.Text);
        }

        // The undo steps of the editor from before Vim keys was turned on have no marker; the caret goes to the change.
        [Fact]
        public void UndoOfAChangeTheEngineDidNotMakePutsTheCaretOnTheChange()
        {
            using VimSession session = new("abc\ndef|\nghi");
            session.Document.Insert(0, "zz");
            session.MoveCaret(session.Document.TextLength);

            session.Keys("u");

            Assert.Equal("abc\ndef\nghi", session.Document.Text);
            Assert.Equal(0, session.Engine.CaretOffset);
        }

        [Fact]
        public void UndoAndRedoWithACount_RunThatManyStepsAndStopAtTheEnds()
        {
            using VimSession session = new("|abcdef");
            session.Keys("xxx");

            session.Keys("2u");
            Assert.Equal("bcdef", session.Document.Text);

            session.Keys("9u");
            Assert.Equal("abcdef", session.Document.Text);

            session.Keys("2<C-r>");
            Assert.Equal("cdef", session.Document.Text);

            session.Keys("9<C-r>");
            Assert.Equal("def", session.Document.Text);
        }
    }
}
