// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Windows;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;

namespace XMAT
{
    // Connects a VimEngine to an AvalonEdit editor. The engine owns the commands, the modes and the register; this class
    // lets the editor's own keys through where Vim has no use for them, keeps the editor's caret and selection where the
    // engine has them, and shows the mode.
    //
    // It listens on the text area as an ordinary handler, so it sees a key after the editor's own shortcuts above the text
    // area (the SQL editor's F5 and Ctrl+Space) and after anything stacked on the text area (a completion window): while
    // either has a use for the key, Vim never sees it.
    internal sealed class VimInputHandler : IDisposable
    {
        private readonly TextEditor _editor;
        private readonly TextArea _area;
        private readonly Action _closeStaleBracket;
        private readonly Action _runScheduledSync;
        private TextDocument _document;
        private VimEngine _engine;
        private bool _active;

        // True while this class is changing the editor for the engine, so that what that does to the editor is not taken
        // for something the user did.
        private bool _syncing;
        private bool _syncPending;

        // True from the start of one of the editor's own edits in Insert mode until the end of its key or text events.
        private bool _bracketOpen;
        private bool _closePending;
        private bool _caretLooksLikeVim;
        private bool _savedOverstrike;
        private object _savedInputMethod;

        internal VimInputHandler(TextEditor editor)
        {
            _editor = editor;
            _area = editor.TextArea;
            _closeStaleBracket = CloseStaleBracket;
            _runScheduledSync = RunScheduledSync;
            _editor.Loaded += Editor_Loaded;
            _editor.Unloaded += Editor_Unloaded;
            if (_editor.IsLoaded)
            {
                Activate();
            }
        }

        public void Dispose()
        {
            _editor.Loaded -= Editor_Loaded;
            _editor.Unloaded -= Editor_Unloaded;
            Deactivate();
            VimKeys.ClearMode(_editor);
        }

        private bool Ready => _active && _document != null;

        private bool IsVisual => _engine.Mode is VimMode.Visual or VimMode.VisualLine;

        private static bool IsEditKey(Key key, bool ctrl, bool shift) => key switch
        {
            Key.Back or Key.Delete or Key.Return => true,
            Key.Tab => !ctrl,
            Key.V or Key.X => ctrl && !shift,
            Key.Insert => shift && !ctrl,
            _ => false,
        };

        private static string MotionFor(Key key) => key switch
        {
            Key.Left => "h",
            Key.Right => "l",
            Key.Up => "k",
            Key.Down => "j",
            Key.Home => "0",
            Key.End => "$",
            _ => null,
        };

        private void Editor_Loaded(object sender, RoutedEventArgs e) => Activate();

        private void Editor_Unloaded(object sender, RoutedEventArgs e) => Deactivate();

        // The engine lives only while the editor is loaded: the document must not keep a hidden editor alive.
        private void Activate()
        {
            if (_active)
            {
                return;
            }

            _active = true;
            _document = _area.Document;
            _engine = new VimEngine(_document, () => _editor.IsReadOnly) { IndentWidth = _editor.Options.IndentationSize };
            _engine.ModeChanged += Engine_ModeChanged;
            _area.PreviewKeyDown += Area_PreviewKeyDown;
            _area.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler(Area_KeyDown), true);
            _area.PreviewTextInput += Area_PreviewTextInput;
            _area.AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler(Area_TextInput), true);
            _area.Caret.PositionChanged += Caret_PositionChanged;
            _area.SelectionChanged += Area_SelectionChanged;
            _area.DocumentChanged += Area_DocumentChanged;
            if (_document != null)
            {
                _document.Changed += Document_Changed;
            }

            Sync();
            ApplyMode();
        }

        private void Deactivate()
        {
            if (!_active)
            {
                return;
            }

            _active = false;
            CloseBracket();
            _area.PreviewKeyDown -= Area_PreviewKeyDown;
            _area.RemoveHandler(Keyboard.KeyDownEvent, new KeyEventHandler(Area_KeyDown));
            _area.PreviewTextInput -= Area_PreviewTextInput;
            _area.RemoveHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler(Area_TextInput));
            _area.Caret.PositionChanged -= Caret_PositionChanged;
            _area.SelectionChanged -= Area_SelectionChanged;
            _area.DocumentChanged -= Area_DocumentChanged;
            if (_document != null)
            {
                _document.Changed -= Document_Changed;
                _document = null;
            }

            _engine.ModeChanged -= Engine_ModeChanged;
            _engine.Dispose();
            _engine = null;
            RestoreCaret();
        }

        private void Area_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key key = e.Key;
            if (!Ready || key is Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed)
            {
                return;
            }

            ModifierKeys modifiers = VimKeys.Modifiers();
            if ((modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0)
            {
                return;
            }

            bool ctrl = (modifiers & ModifierKeys.Control) != 0;
            bool shift = (modifiers & ModifierKeys.Shift) != 0;
            bool escape = (key == Key.Escape && !ctrl) || (key == Key.OemOpenBrackets && ctrl && !shift);
            Sync();

            if (_engine.Mode == VimMode.Insert)
            {
                if (escape)
                {
                    e.Handled = Execute(() => _engine.HandleKey(VimKey.Escape), reveal: true);
                }
                else if (IsEditKey(key, ctrl, shift))
                {
                    OpenBracket();
                }

                return;
            }

            if (escape)
            {
                e.Handled = Execute(() => _engine.HandleKey(VimKey.Escape), reveal: true);
            }
            else if (ctrl)
            {
                // Every Ctrl chord that Vim has no use for (copy, cut, paste, undo, Ctrl+Tab) is the editor's or the host's.
                if (key == Key.R && !shift)
                {
                    e.Handled = Execute(() => _engine.HandleKey(VimKey.Redo), reveal: true);
                }
            }
            else
            {
                HandleCommandKey(e, key, shift);
            }
        }

        private void HandleCommandKey(KeyEventArgs e, Key key, bool shift)
        {
            VimKey? vimKey = key switch
            {
                Key.Return => VimKey.Enter,
                Key.Back => VimKey.Backspace,
                Key.Tab => VimKey.Tab,
                Key.Delete when !shift => VimKey.Delete,
                _ => null,
            };

            if (vimKey != null)
            {
                VimKey pressed = vimKey.Value;
                e.Handled = Execute(() => _engine.HandleKey(pressed), reveal: true);
            }
            else if (key == Key.Insert && !shift)
            {
                // Insert starts Insert mode, as i does, instead of switching the caret between insert and overwrite.
                e.Handled = true;
                if (_engine.Mode == VimMode.Normal)
                {
                    Execute(() => _engine.HandleText("i"), reveal: true);
                }
            }
            else if (IsVisual && MotionFor(key) is string motion)
            {
                e.Handled = Execute(() => _engine.HandleText(motion), reveal: true);
            }
        }

        private void Area_KeyDown(object sender, KeyEventArgs e) => CloseBracket();

        private void Area_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            string text = e.Text;
            if (!Ready || string.IsNullOrEmpty(text))
            {
                return;
            }

            Sync();
            if (_engine.Mode == VimMode.Insert)
            {
                OpenBracket();
            }
            else
            {
                e.Handled = Execute(() => _engine.HandleText(text), reveal: true);
            }
        }

        private void Area_TextInput(object sender, TextCompositionEventArgs e) => CloseBracket();

        private void Caret_PositionChanged(object sender, EventArgs e)
        {
            if (!Ready || _syncing)
            {
                return;
            }

            if (_engine.Mode != VimMode.Insert)
            {
                ScheduleSync();
            }
            else if (!_bracketOpen)
            {
                // A click or an arrow key ends the typing that came before it: what is typed next is a new undo step.
                _engine.ResetUndoContinuation();
            }
        }

        private void Area_SelectionChanged(object sender, EventArgs e) => ScheduleSync();

        private void Document_Changed(object sender, DocumentChangeEventArgs e) => ScheduleSync();

        private void Area_DocumentChanged(object sender, EventArgs e)
        {
            if (!_active)
            {
                return;
            }

            CloseBracket();
            if (_document != null)
            {
                _document.Changed -= Document_Changed;
            }

            _document = _area.Document;
            if (_document != null)
            {
                _document.Changed += Document_Changed;
            }

            _engine.Document = _document;
            ApplyMode();
        }

        private void Engine_ModeChanged(object sender, EventArgs e) => ApplyMode();

        // The engine and the editor both have a caret and a selection. The editor is right whenever this class is not the
        // one that last changed it, so this brings the engine up to date with a click, an arrow key or a mouse selection.
        private void Sync()
        {
            if (!Ready || _syncing)
            {
                return;
            }

            int caret = _area.Caret.Offset;
            if (_engine.Mode == VimMode.Insert)
            {
                _engine.CaretOffset = caret;
                return;
            }

            Selection selection = _area.Selection;
            if (selection is RectangleSelection)
            {
                return;
            }

            bool visual = IsVisual;
            if (selection.IsEmpty)
            {
                if (visual)
                {
                    _engine.GetSelection(out _, out int length);
                    if (length > 0)
                    {
                        Execute(() =>
                        {
                            _engine.Reset();
                            _engine.CaretOffset = caret;
                            return true;
                        });
                    }
                }
                else if (_engine.CaretOffset != caret)
                {
                    Execute(() =>
                    {
                        _engine.CaretOffset = caret;
                        return true;
                    });
                }

                return;
            }

            ISegment segment = selection.SurroundingSegment;
            if (visual && SelectionIsEngines(segment))
            {
                if (_engine.CaretOffset != caret)
                {
                    Execute(() => true);
                }

                return;
            }

            // The caret is at the end the selection was extended to; Visual mode's own caret is on the last character.
            bool backwards = caret <= segment.Offset;
            int anchor = backwards ? segment.EndOffset - 1 : segment.Offset;
            int cursor = backwards ? segment.Offset : Math.Max(segment.Offset, segment.EndOffset - 1);
            Execute(() =>
            {
                _engine.BeginVisual(anchor, cursor);
                return true;
            });
        }

        private bool SelectionIsEngines(ISegment segment)
        {
            _engine.GetSelection(out int start, out int length);
            return segment.Offset == start && segment.Length == length;
        }

        // Something outside the key events changed the editor, such as a mouse click or an edit made from the host. Doing
        // the sync afterwards keeps it to once per change however many events the change raised, and it still comes before
        // the next key press.
        private void ScheduleSync()
        {
            if (!Ready || _syncing || _syncPending || _engine.Mode == VimMode.Insert)
            {
                return;
            }

            _syncPending = true;
            ApplicationDispatch.PostToUi(_editor.Dispatcher, _runScheduledSync);
        }

        private void RunScheduledSync()
        {
            _syncPending = false;
            if (Ready)
            {
                Sync();
                ApplyMode();
            }
        }

        // Runs an engine command and makes the editor's caret and selection what the engine now has.
        private bool Execute(Func<bool> command, bool reveal = false)
        {
            _syncing = true;
            try
            {
                bool handled = command();
                Push();
                if (reveal)
                {
                    _area.Caret.BringCaretToView();
                }

                return handled;
            }
            finally
            {
                _syncing = false;
            }
        }

        private void Push()
        {
            if (IsVisual)
            {
                _engine.GetSelection(out int start, out int length);
                Selection selection = _area.Selection;
                bool same = length == 0
                    ? selection.IsEmpty
                    : !selection.IsEmpty && selection.SurroundingSegment.Offset == start && selection.SurroundingSegment.Length == length;

                // A selection that already covers this is left alone, so that a mouse drag in progress keeps its anchor.
                if (!same)
                {
                    _area.Selection = Selection.Create(_area, start, start + length);
                }
            }
            else if (!_area.Selection.IsEmpty)
            {
                _area.ClearSelection();
            }

            int caret = _engine.CaretOffset;
            if (_area.Caret.Offset != caret)
            {
                _area.Caret.Offset = caret;
            }
        }

        // The editor's own edits in Insert mode go into the undo step the engine started, so that an Insert session is
        // undone as one. The key or text events that make the edit end it; the dispatcher closes it if they somehow never do.
        private void OpenBracket()
        {
            _engine.BeginInsertEdit();
            _bracketOpen = true;
            if (!_closePending)
            {
                _closePending = true;
                ApplicationDispatch.PostToUi(_editor.Dispatcher, _closeStaleBracket);
            }
        }

        private void CloseStaleBracket()
        {
            _closePending = false;
            CloseBracket();
        }

        private void CloseBracket()
        {
            if (_bracketOpen)
            {
                _bracketOpen = false;
                _engine?.EndInsertEdit();
            }
        }

        private void ApplyMode()
        {
            if (!_active)
            {
                return;
            }

            VimMode mode = _engine.Mode;
            if (mode == VimMode.Insert)
            {
                RestoreCaret();
            }
            else
            {
                ShowBlockCaret();
            }

            switch (mode)
            {
                case VimMode.Insert:
                    VimKeys.SetMode(_editor, Localization.GetLocalizedString("A11Y_VIM_MODE_INSERT"), Localization.GetLocalizedString("VIM_MODE_INSERT"));
                    break;
                case VimMode.Visual:
                    VimKeys.SetMode(_editor, Localization.GetLocalizedString("A11Y_VIM_MODE_VISUAL"), Localization.GetLocalizedString("VIM_MODE_VISUAL"));
                    break;
                case VimMode.VisualLine:
                    VimKeys.SetMode(_editor, Localization.GetLocalizedString("A11Y_VIM_MODE_VISUAL_LINE"), Localization.GetLocalizedString("VIM_MODE_VISUAL_LINE"));
                    break;
                default:
                    VimKeys.SetMode(_editor, Localization.GetLocalizedString("A11Y_VIM_MODE_NORMAL"), Localization.GetLocalizedString("VIM_MODE_NORMAL"));
                    break;
            }
        }

        // Normal and Visual mode: a block caret over the character a command acts on, and no input method, so that a key is
        // a command and not the start of a composed character.
        private void ShowBlockCaret()
        {
            if (!_caretLooksLikeVim)
            {
                _caretLooksLikeVim = true;
                _savedOverstrike = _area.OverstrikeMode;
                _savedInputMethod = _area.ReadLocalValue(InputMethod.IsInputMethodEnabledProperty);
            }

            _area.OverstrikeMode = true;
            InputMethod.SetIsInputMethodEnabled(_area, false);
        }

        private void RestoreCaret()
        {
            if (!_caretLooksLikeVim)
            {
                return;
            }

            _caretLooksLikeVim = false;
            _area.OverstrikeMode = _savedOverstrike;
            if (_savedInputMethod is bool enabled)
            {
                InputMethod.SetIsInputMethodEnabled(_area, enabled);
            }
            else
            {
                _area.ClearValue(InputMethod.IsInputMethodEnabledProperty);
            }
        }
    }
}
