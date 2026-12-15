// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Windows;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;

namespace XMAT.Tests
{
    // Keys and text sent to a real editor through WPF's input pipeline, as the keyboard sends them, and the texts of the
    // mode indicator.
    internal static class VimTestInput
    {
        internal const string NormalText = "-- NORMAL --";
        internal const string InsertText = "-- INSERT --";
        internal const string VisualText = "-- VISUAL --";
        internal const string VisualLineText = "-- VISUAL LINE --";

        // The key goes down the way a pressed key does: tunneling first, then, if nothing handled that, bubbling, where the
        // editor's own shortcuts run. Returns whether the tunneling event was handled. The handler is told that MODIFIERS
        // are held; the keyboard itself is not, so the editor's own Ctrl shortcuts do not match.
        internal static bool Press(TextEditor editor, Key key, ModifierKeys modifiers = ModifierKeys.None) =>
            SendKey(editor, key, modifiers, promote: true);

        // Only the tunneling event, which is all it takes to see whether the handler takes the key.
        internal static bool Preview(TextEditor editor, Key key, ModifierKeys modifiers = ModifierKeys.None) =>
            SendKey(editor, key, modifiers, promote: false);

        private static bool SendKey(TextEditor editor, Key key, ModifierKeys modifiers, bool promote)
        {
            TextArea area = editor.TextArea;
            Func<ModifierKeys> keyboard = VimKeys.Modifiers;
            VimKeys.Modifiers = () => modifiers;
            try
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(area), Environment.TickCount, key)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                };
                if (promote)
                {
                    InputManager.Current.ProcessInput(args);
                }
                else
                {
                    area.RaiseEvent(args);
                }

                return args.Handled;
            }
            finally
            {
                VimKeys.Modifiers = keyboard;
            }
        }

        // Each character is its own text input, as typing sends them. Returns whether the last one was handled before the
        // editor could insert it.
        internal static bool TypeText(TextEditor editor, string text)
        {
            bool handled = false;
            foreach (Rune rune in text.EnumerateRunes())
            {
                var composition = new TextComposition(InputManager.Current, editor.TextArea, rune.ToString());
                var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                {
                    RoutedEvent = TextCompositionManager.PreviewTextInputEvent,
                };
                InputManager.Current.ProcessInput(args);
                handled = args.Handled;
            }

            return handled;
        }

        internal static string Mode(TextEditor editor) => VimKeys.GetModeText(editor);
    }
}
