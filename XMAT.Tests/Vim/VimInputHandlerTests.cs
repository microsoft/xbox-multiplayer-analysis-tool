// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;
using static XMAT.Tests.VimTestInput;

namespace XMAT.Tests
{
    // The engine has its own tests; these run the handler that connects it to a real AvalonEdit editor, with keys and text
    // sent through WPF's input pipeline as the keyboard sends them.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class VimInputHandlerTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public VimInputHandlerTests(CaptureUiApplicationFixture application)
        {
            _application = application;
            Localization.LoadLanguage("en-us");
        }

        // An editor with TEXT, focused and with Vim keys on unless VIM is false, in the shared test window.
        private void Run(string text, Action<TextEditor> test, bool vim = true) =>
            _application.Run(window =>
            {
                var editor = new TextEditor { Text = text };
                WpfTestHost.Show(window, editor);
                Keyboard.Focus(editor.TextArea);
                Assert.True(editor.TextArea.IsKeyboardFocused);
                if (vim)
                {
                    VimKeys.SetIsEnabled(editor, true);
                }

                try
                {
                    test(editor);
                }
                finally
                {
                    VimKeys.SetIsEnabled(editor, false);
                }
            });

        // The mode indicator and the caret.

        [Fact]
        public void TurningVimOn_StartsInNormalMode_WithABlockCaretAndNoInputMethod() => Run("abc", editor =>
        {
            Assert.Equal(NormalText, VimKeys.GetModeText(editor));
            Assert.Equal("Vim normal mode", VimKeys.GetModeName(editor));
            Assert.True(editor.TextArea.OverstrikeMode);
            Assert.False(InputMethod.GetIsInputMethodEnabled(editor.TextArea));
        });

        [Fact]
        public void TurningVimOff_RemovesTheModeAndTheKeys() => Run("abc", editor =>
        {
            VimKeys.SetIsEnabled(editor, false);

            Assert.Equal(string.Empty, VimKeys.GetModeText(editor));
            Assert.Equal(string.Empty, VimKeys.GetModeName(editor));
            Assert.False(editor.TextArea.OverstrikeMode);
            Assert.Same(DependencyProperty.UnsetValue, editor.TextArea.ReadLocalValue(InputMethod.IsInputMethodEnabledProperty));
            Assert.False(Press(editor, Key.Escape));
            Assert.False(TypeText(editor, "x"));
            Assert.Equal("xabc", editor.Text);
        });

        [Theory]
        [InlineData(false, null)]
        [InlineData(true, null)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void TurningVimOff_PutsBackTheCaretAndInputMethodTheEditorHad(bool overstrike, bool? inputMethod) => Run("abc", editor =>
        {
            TextArea area = editor.TextArea;
            area.OverstrikeMode = overstrike;
            if (inputMethod is bool enabled)
            {
                InputMethod.SetIsInputMethodEnabled(area, enabled);
            }

            VimKeys.SetIsEnabled(editor, true);
            Assert.True(area.OverstrikeMode);
            Assert.False(InputMethod.GetIsInputMethodEnabled(area));

            VimKeys.SetIsEnabled(editor, false);
            Assert.Equal(overstrike, area.OverstrikeMode);
            if (inputMethod is bool expected)
            {
                Assert.Equal(expected, InputMethod.GetIsInputMethodEnabled(area));
            }
            else
            {
                Assert.Same(DependencyProperty.UnsetValue, area.ReadLocalValue(InputMethod.IsInputMethodEnabledProperty));
            }
        }, vim: false);

        [Fact]
        public void TheModeFollowsTheKeys_AndOnlyInsertModeHasTheEditorsOwnCaret() => Run("abc", editor =>
        {
            TextArea area = editor.TextArea;

            TypeText(editor, "i");
            Assert.Equal(InsertText, Mode(editor));
            Assert.Equal("Vim insert mode", VimKeys.GetModeName(editor));
            Assert.False(area.OverstrikeMode);
            Assert.True(InputMethod.GetIsInputMethodEnabled(area));

            Assert.True(Press(editor, Key.Escape));
            Assert.Equal(NormalText, Mode(editor));
            Assert.True(area.OverstrikeMode);
            Assert.False(InputMethod.GetIsInputMethodEnabled(area));

            TypeText(editor, "v");
            Assert.Equal(VisualText, Mode(editor));
            Assert.Equal("Vim visual mode", VimKeys.GetModeName(editor));
            Assert.True(area.OverstrikeMode);

            Press(editor, Key.Escape);
            TypeText(editor, "V");
            Assert.Equal(VisualLineText, Mode(editor));
            Assert.Equal("Vim visual line mode", VimKeys.GetModeName(editor));
            Assert.True(area.OverstrikeMode);
        });

        // Normal mode.

        [Fact]
        public void NormalMode_TakesATypedCharacterAsACommand_AndNeverInsertsIt() => Run("one two three", editor =>
        {
            Assert.True(TypeText(editor, "w"));
            Assert.True(TypeText(editor, "x"));
            Assert.True(TypeText(editor, "#"));

            Assert.Equal("one wo three", editor.Text);
        });

        [Theory]
        [InlineData(Key.C, ModifierKeys.Control)]
        [InlineData(Key.X, ModifierKeys.Control)]
        [InlineData(Key.V, ModifierKeys.Control)]
        [InlineData(Key.Z, ModifierKeys.Control)]
        [InlineData(Key.Y, ModifierKeys.Control)]
        [InlineData(Key.A, ModifierKeys.Control)]
        [InlineData(Key.D, ModifierKeys.Control)]
        [InlineData(Key.R, ModifierKeys.Control | ModifierKeys.Shift)]
        [InlineData(Key.Tab, ModifierKeys.Control)]
        [InlineData(Key.Return, ModifierKeys.Control)]
        [InlineData(Key.Space, ModifierKeys.Control)]
        [InlineData(Key.Left, ModifierKeys.Control)]
        [InlineData(Key.Home, ModifierKeys.Control)]
        [InlineData(Key.Insert, ModifierKeys.Control)]
        [InlineData(Key.Insert, ModifierKeys.Shift)]
        [InlineData(Key.Back, ModifierKeys.Control)]
        [InlineData(Key.Delete, ModifierKeys.Control)]
        [InlineData(Key.Delete, ModifierKeys.Shift)]
        [InlineData(Key.Escape, ModifierKeys.Control)]
        [InlineData(Key.Escape, ModifierKeys.Alt)]
        [InlineData(Key.X, ModifierKeys.Alt)]
        [InlineData(Key.Left, ModifierKeys.Alt)]
        [InlineData(Key.X, ModifierKeys.Windows)]
        [InlineData(Key.F1, ModifierKeys.None)]
        [InlineData(Key.F5, ModifierKeys.None)]
        [InlineData(Key.PageUp, ModifierKeys.None)]
        [InlineData(Key.PageDown, ModifierKeys.None)]
        [InlineData(Key.Left, ModifierKeys.None)]
        [InlineData(Key.Right, ModifierKeys.None)]
        [InlineData(Key.Up, ModifierKeys.None)]
        [InlineData(Key.Down, ModifierKeys.None)]
        [InlineData(Key.Home, ModifierKeys.None)]
        [InlineData(Key.End, ModifierKeys.None)]
        [InlineData(Key.ImeProcessed, ModifierKeys.None)]
        [InlineData(Key.System, ModifierKeys.None)]
        [InlineData(Key.None, ModifierKeys.None)]
        public void NormalMode_LeavesTheKeysItHasNoUseForToTheEditorAndItsHost(Key key, ModifierKeys modifiers) => Run("abc\ndef", editor =>
        {
            editor.CaretOffset = 1;
            WpfTestHost.Pump();

            Assert.False(Preview(editor, key, modifiers));

            Assert.Equal("abc\ndef", editor.Text);
            Assert.Equal(1, editor.CaretOffset);
            Assert.Equal(NormalText, Mode(editor));
        });

        [Fact]
        public void NormalMode_TakesEnterBackspaceTabAndDelete_AsVimDoes() => Run("abc\ndef", editor =>
        {
            Assert.True(Press(editor, Key.Return));
            Assert.Equal(4, editor.CaretOffset);

            // Normal mode cannot rest on the line break, so Backspace goes to the last character of the line above.
            Assert.True(Press(editor, Key.Back));
            Assert.Equal(2, editor.CaretOffset);

            Assert.True(Press(editor, Key.Tab));
            Assert.Equal(2, editor.CaretOffset);

            editor.CaretOffset = 0;
            Assert.True(Press(editor, Key.Delete));
            Assert.Equal("bc\ndef", editor.Text);
            Assert.Equal(NormalText, Mode(editor));
        });

        [Fact]
        public void NormalMode_TakesEscapeAndCtrlOpenBracket() => Run("abc", editor =>
        {
            Assert.True(Press(editor, Key.Escape));
            Assert.True(Press(editor, Key.OemOpenBrackets, ModifierKeys.Control));
            Assert.Equal("abc", editor.Text);
            Assert.Equal(NormalText, Mode(editor));
        });

        [Fact]
        public void TheInsertKey_StartsInsertMode_AsITheKeyDoes_InsteadOfTogglingOverwrite() => Run("abc", editor =>
        {
            Assert.True(Press(editor, Key.Insert));
            Assert.Equal(InsertText, Mode(editor));
            Assert.False(editor.TextArea.OverstrikeMode);

            Assert.False(Press(editor, Key.Insert));
            Assert.Equal(InsertText, Mode(editor));
        });

        [Fact]
        public void CtrlR_RedoesWhatUUndid() => Run("abc", editor =>
        {
            TypeText(editor, "x");
            Assert.Equal("bc", editor.Text);
            TypeText(editor, "u");
            Assert.Equal("abc", editor.Text);

            Assert.True(Press(editor, Key.R, ModifierKeys.Control));
            Assert.Equal("bc", editor.Text);
        });

        [Fact]
        public void ACaretMovedByAClick_IsWhereTheNextCommandActs_EvenBeforeTheEditorHasIdled() => Run("abcdefgh", editor =>
        {
            TypeText(editor, "l");
            editor.CaretOffset = 5;

            TypeText(editor, "x");

            Assert.Equal("abcdegh", editor.Text);
        });

        [Fact]
        public void ACaretClickedPastTheEndOfALine_IsPutOntoItsLastCharacter_EachTimeTheEditorIdles() => Run("abc\ndef", editor =>
        {
            editor.CaretOffset = 3;

            WpfTestHost.Pump();

            Assert.Equal(2, editor.CaretOffset);

            editor.CaretOffset = 7;

            WpfTestHost.Pump();

            Assert.Equal(6, editor.CaretOffset);
        });

        [Fact]
        public void AReadOnlyEditor_KeepsItsTextAndStaysInNormalMode() => Run("abc\ndef", editor =>
        {
            editor.IsReadOnly = true;

            Assert.True(TypeText(editor, "x"));
            Assert.True(TypeText(editor, "dd"));
            Assert.True(TypeText(editor, "i"));
            Assert.True(TypeText(editor, "x"));

            Assert.Equal("abc\ndef", editor.Text);
            Assert.Equal(NormalText, Mode(editor));
        });

        // Insert mode.

        [Fact]
        public void InsertMode_InsertsWhatIsTyped_AndEscapeMovesTheCaretBackOntoTheLastCharacter() => Run("abc", editor =>
        {
            TypeText(editor, "i");
            Assert.False(TypeText(editor, "xy"));
            Assert.Equal("xyabc", editor.Text);

            Assert.True(Press(editor, Key.Escape));

            Assert.Equal(NormalText, Mode(editor));
            Assert.Equal(1, editor.CaretOffset);
        });

        [Fact]
        public void AnInsertSession_IsOneUndoStep() => Run("abc", editor =>
        {
            TypeText(editor, "ixyz");
            Press(editor, Key.Escape);
            Assert.Equal("xyzabc", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("abc", editor.Text);

            Press(editor, Key.R, ModifierKeys.Control);
            Assert.Equal("xyzabc", editor.Text);
        });

        [Fact]
        public void AnInsertSessionWithEnterAndBackspace_IsStillOneUndoStep() => Run("abc\ndef", editor =>
        {
            TypeText(editor, "ix");
            Press(editor, Key.Return);
            TypeText(editor, "y");
            Press(editor, Key.Back);
            TypeText(editor, "z");
            Press(editor, Key.Escape);
            Assert.Equal("x\nzabc\ndef", editor.Text);

            TypeText(editor, "u");

            Assert.Equal("abc\ndef", editor.Text);
        });

        [Theory]
        [InlineData("o", "abc\nxyz\ndef")]
        [InlineData("O", "xyz\nabc\ndef")]
        [InlineData("cc", "xyz\ndef")]
        public void ACommandThatStartsAnInsertSession_IsUndoneWithWhatIsTypedAfterIt(string command, string expected) => Run("abc\ndef", editor =>
        {
            TypeText(editor, command + "xyz");
            Press(editor, Key.Escape);
            Assert.Equal(expected, editor.Text);

            TypeText(editor, "u");

            Assert.Equal("abc\ndef", editor.Text);
        });

        [Fact]
        public void AnArrowKeyInInsertMode_EndsTheUndoStepBeforeIt() => Run("abc", editor =>
        {
            TypeText(editor, "ia");
            Press(editor, Key.Right);
            TypeText(editor, "b");
            Press(editor, Key.Escape);
            Assert.Equal("aabbc", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("aabc", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("abc", editor.Text);
        });

        [Fact]
        public void AnArrowKeyRightAfterAnEditKeyInInsertMode_EndsTheUndoStepBeforeIt() => Run("abc", editor =>
        {
            TypeText(editor, "ixy");
            Press(editor, Key.Back);
            Press(editor, Key.Right);
            TypeText(editor, "z");
            Press(editor, Key.Escape);
            Assert.Equal("xazbc", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("xabc", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("abc", editor.Text);
        });

        [Fact]
        public void ACaretMovedByTheHostInInsertMode_EndsTheUndoStepBeforeIt() => Run("abc", editor =>
        {
            TypeText(editor, "ia");
            editor.CaretOffset = 0;
            TypeText(editor, "b");
            Press(editor, Key.Escape);
            Assert.Equal("baabc", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("aabc", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("abc", editor.Text);
        });

        [Theory]
        [InlineData(Key.Delete, "xbc")]
        [InlineData(Key.Tab, "x\tabc")]
        public void AnEditKeyInInsertMode_IsPartOfTheInsertSessionsUndoStep(Key key, string expected) => Run("abc", editor =>
        {
            TypeText(editor, "ix");
            Assert.False(Press(editor, key));
            Press(editor, Key.Escape);
            Assert.Equal(expected, editor.Text);

            TypeText(editor, "u");

            Assert.Equal("abc", editor.Text);
        });

        [Theory]
        [InlineData(Key.V, ModifierKeys.Control)]
        [InlineData(Key.Insert, ModifierKeys.Shift)]
        public void APasteInInsertMode_IsPartOfTheInsertSessionsUndoStep(Key key, ModifierKeys modifiers) => Run("abc", editor =>
        {
            StandInForTheEditorsCommand(editor, ApplicationCommands.Paste, key, area => area.PerformTextInput("P"));

            TypeText(editor, "ix");
            Assert.False(Press(editor, key, modifiers));
            Press(editor, Key.Escape);
            Assert.Equal("xPabc", editor.Text);

            TypeText(editor, "u");

            Assert.Equal("abc", editor.Text);
        });

        [Fact]
        public void ACutInInsertMode_IsPartOfTheInsertSessionsUndoStep() => Run("abc", editor =>
        {
            StandInForTheEditorsCommand(editor, ApplicationCommands.Cut, Key.X, area => area.Selection.ReplaceSelectionWithText(string.Empty));

            TypeText(editor, "ix");
            editor.Select(1, 2);
            Assert.False(Press(editor, Key.X, ModifierKeys.Control));
            TypeText(editor, "y");
            Press(editor, Key.Escape);
            Assert.Equal("xyc", editor.Text);

            // The selection ended the typing before it, so the cut and what is typed after it are the step that is undone.
            TypeText(editor, "u");

            Assert.Equal("xabc", editor.Text);
        });

        [Fact]
        public void CtrlShiftOpenBracket_IsNotEscape() => Run("abc", editor =>
        {
            TypeText(editor, "i");

            Assert.False(Preview(editor, Key.OemOpenBrackets, ModifierKeys.Control | ModifierKeys.Shift));
            Assert.Equal(InsertText, Mode(editor));

            Assert.True(Preview(editor, Key.OemOpenBrackets, ModifierKeys.Control));
            Assert.Equal(NormalText, Mode(editor));
        });

        [Fact]
        public void TheHostReplacingTheTextInInsertMode_KeepsInsertModeAndTheKeys() => Run("abc", editor =>
        {
            TypeText(editor, "ix");

            editor.Text = "new text";
            TypeText(editor, "y");

            Assert.Equal("ynew text", editor.Text);
            Assert.Equal(InsertText, Mode(editor));
        });

        [Fact]
        public void AnUndoStepNoKeyEventEnded_IsClosedByTheDispatcher_SoTheHostCanStillReplaceTheText() => Run("abc", editor =>
        {
            TypeText(editor, "ix");

            // The tunneling half of an edit key arrives and the bubbling half never does.
            Assert.False(Preview(editor, Key.Back));
            WpfTestHost.Pump();

            editor.Text = "new text";

            Assert.Equal("new text", editor.Text);
            Assert.Equal(InsertText, Mode(editor));
        });

        [Fact]
        public void TheEditorsOwnUndoCommand_WorksInInsertMode() => Run("abc", editor =>
        {
            TypeText(editor, "ix");
            Assert.Equal("xabc", editor.Text);

            ApplicationCommands.Undo.Execute(null, editor.TextArea);
            Assert.Equal("abc", editor.Text);

            TypeText(editor, "y");
            Assert.Equal(4, editor.Text.Length);
            Assert.Contains("y", editor.Text);
            Assert.Equal(InsertText, Mode(editor));
        });

        // Keys that something stacked on the text area, such as a completion window, takes.

        [Fact]
        public void AKeyAStackedHandlerTakes_NeverReachesVim() => Run("abc", editor =>
        {
            TextArea area = editor.TextArea;
            var eater = new KeyEater(area, Key.Escape, Key.Delete);
            area.PushStackedInputHandler(eater);
            try
            {
                TypeText(editor, "i");
                Assert.True(Press(editor, Key.Escape));
                Assert.Equal(InsertText, Mode(editor));
            }
            finally
            {
                area.PopStackedInputHandler(eater);
            }

            Assert.True(Press(editor, Key.Escape));
            Assert.Equal(NormalText, Mode(editor));

            area.PushStackedInputHandler(eater);
            try
            {
                Assert.True(Press(editor, Key.Delete));
                Assert.Equal("abc", editor.Text);
            }
            finally
            {
                area.PopStackedInputHandler(eater);
            }

            Assert.True(Press(editor, Key.Delete));
            Assert.Equal("bc", editor.Text);
        });

        [Fact]
        public void TextAnAncestorTakes_NeverReachesVim() => Run("abc", editor =>
        {
            editor.PreviewTextInput += (_, e) => e.Handled = e.Text == "x";

            TypeText(editor, "x");
            Assert.Equal("abc", editor.Text);

            TypeText(editor, "l");
            Assert.Equal(1, editor.CaretOffset);
            Assert.Equal(NormalText, Mode(editor));
        });

        // Visual mode follows the editor's selection, however the selection was made.

        [Fact]
        public void ASelectionMadeInNormalMode_EntersVisualMode_AndTheCommandsActOnIt() => Run("abcdefgh", editor =>
        {
            editor.Select(2, 3);
            WpfTestHost.Pump();

            Assert.Equal(VisualText, Mode(editor));
            Assert.Equal(2, editor.SelectionStart);
            Assert.Equal(3, editor.SelectionLength);

            TypeText(editor, "d");

            Assert.Equal("abfgh", editor.Text);
            Assert.Equal(NormalText, Mode(editor));
        });

        [Fact]
        public void ABackwardSelection_KeepsItsDirection_UntilAVisualCommandMovesIt() => Run("abcdefgh", editor =>
        {
            TextArea area = editor.TextArea;
            area.Selection = Selection.Create(area, 5, 2);
            area.Caret.Offset = 2;
            WpfTestHost.Pump();

            Assert.Equal(VisualText, Mode(editor));
            Assert.Equal(5, area.Document.GetOffset(area.Selection.StartPosition.Location));

            TypeText(editor, "h");

            Assert.Equal(1, editor.SelectionStart);
            Assert.Equal(4, editor.SelectionLength);
        });

        [Fact]
        public void ASelectionTheEditorExtends_InNormalMode_EntersVisualMode() => Run("abc", editor =>
        {
            System.Windows.Documents.EditingCommands.SelectRightByCharacter.Execute(null, editor.TextArea);
            WpfTestHost.Pump();

            Assert.Equal(VisualText, Mode(editor));
            Assert.Equal(0, editor.SelectionStart);
            Assert.Equal(1, editor.SelectionLength);
        });

        [Fact]
        public void ASelectionSetWithoutMovingTheCaret_InNormalMode_EntersVisualMode() => Run("abcdefgh", editor =>
        {
            editor.TextArea.Selection = Selection.Create(editor.TextArea, 0, 3);
            Assert.Equal(0, editor.CaretOffset);
            WpfTestHost.Pump();

            Assert.Equal(VisualText, Mode(editor));
            Assert.Equal(0, editor.SelectionStart);
            Assert.Equal(3, editor.SelectionLength);
        });

        // The editor follows what the host has done once it is done, so the indicator does not flash Visual mode.
        [Fact]
        public void ASelectionTheHostMakesAndUndoesBeforeTheEditorIdles_NeverShowsVisualMode() => Run("abcdefgh", editor =>
        {
            var shown = new List<string>();
            EventHandler record = (_, _) => shown.Add(Mode(editor));
            var modeText = DependencyPropertyDescriptor.FromProperty(VimKeys.ModeTextProperty, typeof(TextEditor));
            modeText.AddValueChanged(editor, record);
            try
            {
                editor.Select(1, 3);
                editor.Select(5, 0);
                WpfTestHost.Pump();
            }
            finally
            {
                modeText.RemoveValueChanged(editor, record);
            }

            Assert.Empty(shown);
            Assert.Equal(NormalText, Mode(editor));
            Assert.Equal(5, editor.CaretOffset);
        });

        [Fact]
        public void AClickInVisualMode_EndsItAndMovesTheCaretToTheClick() => Run("abcdefgh", editor =>
        {
            TypeText(editor, "vll");
            Assert.Equal(VisualText, Mode(editor));

            editor.TextArea.ClearSelection();
            editor.CaretOffset = 6;
            WpfTestHost.Pump();

            Assert.Equal(NormalText, Mode(editor));
            TypeText(editor, "x");
            Assert.Equal("abcdefh", editor.Text);
        });

        [Fact]
        public void TextRemovedByTheHostFromUnderTheSelection_EndsVisualMode_AndTheIndicatorSaysSo() => Run("abc", editor =>
        {
            TypeText(editor, "v");
            Assert.Equal(VisualText, Mode(editor));

            editor.Document.Remove(0, 1);
            WpfTestHost.Pump();

            Assert.Equal(NormalText, Mode(editor));
            Assert.Equal(0, editor.SelectionLength);
        });

        [Fact]
        public void TextInsertedByTheHostBeforeTheSelection_MovesTheSelectionAlong() => Run("abcdefgh", editor =>
        {
            editor.Select(2, 3);
            WpfTestHost.Pump();

            editor.Document.Insert(0, "ZZ");
            WpfTestHost.Pump();

            Assert.Equal(VisualText, Mode(editor));
            Assert.Equal(4, editor.SelectionStart);
            Assert.Equal(3, editor.SelectionLength);

            TypeText(editor, "d");

            Assert.Equal("ZZabfgh", editor.Text);
        });

        [Fact]
        public void ARectangleSelection_IsLeftAlone() => Run("abcd\nefgh\nijkl", editor =>
        {
            TextArea area = editor.TextArea;
            area.Selection = new RectangleSelection(area, new TextViewPosition(1, 2), new TextViewPosition(2, 4));
            WpfTestHost.Pump();

            Assert.IsType<RectangleSelection>(area.Selection);
            Assert.Equal(NormalText, Mode(editor));
        });

        [Fact]
        public void ASelectionMadeInInsertMode_StaysInInsertMode_AndTypingReplacesIt() => Run("abcd", editor =>
        {
            TypeText(editor, "i");

            editor.Select(1, 2);
            WpfTestHost.Pump();
            Assert.Equal(InsertText, Mode(editor));

            TypeText(editor, "X");

            Assert.Equal("aXd", editor.Text);
            Assert.Equal(InsertText, Mode(editor));
        });

        [Fact]
        public void ArrowKeysInVisualMode_MoveTheSelectionAsHAndLDo() => Run("abcdefgh", editor =>
        {
            TypeText(editor, "v");

            Assert.True(Press(editor, Key.Right));
            Assert.Equal(2, editor.SelectionLength);

            Assert.True(Press(editor, Key.Delete));
            Assert.Equal("cdefgh", editor.Text);
            Assert.Equal(NormalText, Mode(editor));
        });

        [Fact]
        public void EscapeInVisualMode_ReturnsToNormalMode_WithoutASelection() => Run("abcdefgh", editor =>
        {
            TypeText(editor, "vl");
            Assert.Equal(2, editor.SelectionLength);

            Assert.True(Press(editor, Key.Escape));

            Assert.Equal(NormalText, Mode(editor));
            Assert.Equal(0, editor.SelectionLength);
            Assert.Equal(1, editor.CaretOffset);
        });

        // The editor pushes the caret it had before a change onto the undo stack too; Vim's caret is the one that counts.
        [Fact]
        public void UndoAndRedo_PutTheCaretWhereVimDoes_NotWhereItWasBeforeTheChange() => Run("abc\ndef\nghi", editor =>
        {
            TypeText(editor, "ljdd");
            Assert.Equal("abc\nghi", editor.Text);

            TypeText(editor, "u");
            Assert.Equal("abc\ndef\nghi", editor.Text);
            Assert.Equal(4, editor.CaretOffset);

            Press(editor, Key.R, ModifierKeys.Control);
            Assert.Equal("abc\nghi", editor.Text);
            Assert.Equal(4, editor.CaretOffset);
        });

        // The editor leaving and entering the window.

        [Fact]
        public void AnEditorLeavingTheWindow_GetsItsOwnCaretBack_AndHasTheBlockCaretOnComingBack() => _application.Run(window =>
        {
            var editor = new TextEditor { Text = "abc" };
            WpfTestHost.Show(window, editor);
            VimKeys.SetIsEnabled(editor, true);
            try
            {
                Assert.True(editor.TextArea.OverstrikeMode);

                window.Content = null;
                WpfTestHost.Pump();

                Assert.False(editor.IsLoaded);
                Assert.False(editor.TextArea.OverstrikeMode);
                Assert.Same(DependencyProperty.UnsetValue, editor.TextArea.ReadLocalValue(InputMethod.IsInputMethodEnabledProperty));

                WpfTestHost.Show(window, editor);

                Assert.True(editor.IsLoaded);
                Assert.True(editor.TextArea.OverstrikeMode);
                Assert.False(InputMethod.GetIsInputMethodEnabled(editor.TextArea));
            }
            finally
            {
                VimKeys.SetIsEnabled(editor, false);
            }
        });

        [Fact]
        public void AnEditorLeavingTheWindowInInsertMode_ComesBackInNormalMode() => _application.Run(window =>
        {
            var editor = new TextEditor { Text = "abc" };
            WpfTestHost.Show(window, editor);
            VimKeys.SetIsEnabled(editor, true);
            try
            {
                Keyboard.Focus(editor.TextArea);
                TypeText(editor, "i");
                Assert.Equal(InsertText, Mode(editor));

                window.Content = null;
                WpfTestHost.Pump();
                WpfTestHost.Show(window, editor);
                Keyboard.Focus(editor.TextArea);

                Assert.Equal(NormalText, Mode(editor));
                Assert.True(TypeText(editor, "x"));
                Assert.Equal("bc", editor.Text);
            }
            finally
            {
                VimKeys.SetIsEnabled(editor, false);
            }
        });

        // The editor's clipboard shortcuts need the keyboard itself to hold the modifier, which a test cannot do, and their
        // commands would use the clipboard. The stand-in takes the same key, ahead of the editor's own bindings, and makes
        // the same kind of edit without it.
        private static void StandInForTheEditorsCommand(TextEditor editor, RoutedCommand command, Key key, Action<TextArea> edit)
        {
            TextArea area = editor.TextArea;
            area.InputBindings.Insert(0, new InputBinding(command, new KeyOnlyGesture(key)));
            var binding = new CommandBinding(command);
            binding.PreviewCanExecute += (_, e) =>
            {
                e.CanExecute = true;
                e.Handled = true;
            };
            binding.CanExecute += (_, e) => e.CanExecute = true;
            binding.PreviewExecuted += (_, e) =>
            {
                edit(area);
                e.Handled = true;
            };
            editor.CommandBindings.Add(binding);
        }

        private sealed class KeyOnlyGesture(Key key) : InputGesture
        {
            public override bool Matches(object targetElement, InputEventArgs inputEventArgs) =>
                inputEventArgs is KeyEventArgs pressed && pressed.Key == key;
        }

        private sealed class KeyEater(TextArea area, params Key[] keys) : TextAreaStackedInputHandler(area)
        {
            public override void OnPreviewKeyDown(KeyEventArgs e)
            {
                if (Array.IndexOf(keys, e.Key) >= 0)
                {
                    e.Handled = true;
                }
            }
        }
    }
}
