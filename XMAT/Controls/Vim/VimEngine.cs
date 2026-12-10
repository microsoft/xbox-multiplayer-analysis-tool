// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using ICSharpCode.AvalonEdit.Document;

namespace XMAT
{
    // Vim-style modal editing over an AvalonEdit document. It has no WPF types: VimInputHandler feeds it typed text and
    // keys and mirrors its caret and selection to the editor. It follows Vim's own algorithms (word motions, how an
    // operator turns a motion into a range, how a delete moves the caret, undo and redo) and a real Vim checks its tests.
    //
    // A position is a line number (1-based) and a column (0-based UTF-16 index). The column one past the last character is
    // Vim's "NUL" position: Insert mode and Visual mode may rest there, Normal mode never does (except on an empty line).
    internal sealed partial class VimEngine : IDisposable
    {
        private const int MaxCount = 99999999;
        private const int MaxPasteLength = 16 * 1024 * 1024;

        // Vim commands that take the next character as an argument and are not supported here. They are ignored together
        // with that character, so that it does not run as a command of its own (rx must not delete).
        private const string PrefixKeys = "rfFtTmqzZ@'`\"[]";

        // Stands for an operator this engine does not have (> < = ! and gu gU g~ g? gq gw g@ g= g< g>). It is read like d, c
        // and y, so that the motion or text object that follows is taken along with it, and then nothing happens.
        private const char IgnoredOperator = '\u0001';

        // Commands that are not supported but are followed by text meant for them. What is typed for a command line (after :,
        // / or ?) is ignored up to Enter or Esc, and what is typed for s, S or R up to Esc, so that it does not run as
        // commands and change the document.
        private enum Ignoring
        {
            None,
            Line,
            Text,
        }

        private readonly Func<bool> _isReadOnly;
        private TextDocument _doc;
        private Pos _cur = new(1, 0);
        private Pos _anchor;
        private int _want;
        private bool _wantStale = true;
        private char _op;
        private int _opCount;
        private int _count;
        private bool _gPending;
        private bool _skipNext;
        private Ignoring _ignoring;
        private char _ignoredKey;
        private string _register;
        private bool _registerLines;
        private int _lastOffset;
        private int _edits;
        private int _indentEdits = -1;
        private int _indentLine;
        private bool _modified;
        private bool _busy;
        private bool _undoing;
        private int _minChanged;
        private bool _bracketOpen;
        private TextDocument _bracketDoc;
        private int _bracketEdits;

        // Set while Insert mode follows a "c" that changed no text, until something is typed or the caret moves: where
        // that "c" began. Vim starts the undo step there, not where the typing starts.
        private Pos? _insertStart;
        private int _indentWidth = 4;
        private VimMode _mode;
        private VimMode _reportedMode;

        private readonly record struct Pos(int Line, int Col);

        internal VimEngine(TextDocument document, Func<bool> isReadOnly)
        {
            _isReadOnly = isReadOnly ?? (() => false);
            Document = document;
        }

        internal event EventHandler ModeChanged;

        internal VimMode Mode => _mode;

        // True while the caret is on an Insert-mode change that the next typed text must join, so that "cw", typing and
        // Esc undo together. It is false when the next typed character should start its own undo step.
        internal bool InsertContinuesUndo { get; private set; }

        // The width of one shift (">" and "<") and of a tab, in columns. The engine writes indentation as spaces.
        internal int IndentWidth
        {
            get => _indentWidth;
            set => _indentWidth = Math.Clamp(value, 1, 64);
        }

        // The line break to write in a document that has none yet to copy; a document that has one is followed, like the
        // editor's own Enter key does.
        internal string NewLine { get; set; } = Environment.NewLine;

        internal TextDocument Document
        {
            get => _doc;
            set
            {
                if (ReferenceEquals(_doc, value))
                {
                    return;
                }

                CloseBracket();
                if (_doc != null)
                {
                    _doc.Changed -= OnDocumentChanged;
                }

                _doc = value;
                _lastOffset = 0;
                _cur = new Pos(1, 0);
                if (_doc != null)
                {
                    _doc.Changed += OnDocumentChanged;
                }

                Reset();
            }
        }

        // The caret, as a document offset. Setting it moves the engine's caret, as the editor does when someone clicks or
        // Insert-mode typing moves it; the column the caret wants on the next up or down move resets unless the offset is
        // the one the engine itself last reported.
        internal int CaretOffset
        {
            get => _doc == null ? 0 : OffsetOf(_cur);
            set
            {
                if (_doc == null)
                {
                    return;
                }

                value = Math.Clamp(value, 0, _doc.TextLength);
                if (value == _lastOffset && _cur.Line <= _doc.LineCount && OffsetOf(_cur) == value)
                {
                    return;
                }

                _cur = PosAt(value);
                _wantStale = true;
                _insertStart = null;
                ClearPending();
                if (_mode == VimMode.Normal)
                {
                    ClampNormal();
                }

                _lastOffset = OffsetOf(_cur);
            }
        }

        // The selection Visual mode shows: from the start of the covered text, for a length that includes the line break
        // when the selection reaches the end of a line.
        internal void GetSelection(out int start, out int length)
        {
            if (!IsVisual || _doc == null)
            {
                start = CaretOffset;
                length = 0;
                return;
            }

            Pos lo = Lt(_anchor, _cur) ? _anchor : _cur;
            Pos hi = Lt(_anchor, _cur) ? _cur : _anchor;
            if (_mode == VimMode.VisualLine)
            {
                DocumentLine first = Ln(lo.Line);
                DocumentLine last = Ln(hi.Line);
                start = first.Offset;
                length = last.EndOffset + last.DelimiterLength - first.Offset;
                return;
            }

            start = OffsetOf(lo);
            DocumentLine hiLine = Ln(hi.Line);
            int end = OffsetOf(hi) + (hi.Col < hiLine.Length ? CharLenAt(hi) : hiLine.DelimiterLength);
            length = end - start;
        }

        // Starts Visual mode over text that was selected another way, such as with the mouse: the anchor is one end and the
        // caret is the character the selection ends on.
        internal void BeginVisual(int anchorOffset, int caretOffset)
        {
            if (_doc == null)
            {
                return;
            }

            ClearPending();
            _anchor = AlignedPosAt(anchorOffset);
            _cur = AlignedPosAt(caretOffset);
            _wantStale = true;
            _mode = VimMode.Visual;
            Publish();
        }

        // The position of an offset, moved to the start of the character when it is in the middle of a surrogate pair.
        private Pos AlignedPosAt(int offset)
        {
            Pos p = PosAt(offset);
            return new Pos(p.Line, Align(p.Line, p.Col));
        }

        // Back to a plain Normal mode, dropping any command that was half typed.
        internal void Reset()
        {
            ClearPending();
            _indentEdits = -1;
            _mode = VimMode.Normal;
            InsertContinuesUndo = false;
            if (_doc != null)
            {
                _cur = PosAt(Math.Clamp(_lastOffset, 0, _doc.TextLength));
                ClampNormal();
                _wantStale = true;
            }

            Publish();
        }

        public void Dispose() => Document = null;

        // Handles typed text. In Insert mode it returns false so the editor inserts the text as usual; in Normal and Visual
        // mode it returns true: every character is a command or is ignored, and none is inserted.
        internal bool HandleText(string text)
        {
            if (_doc == null || string.IsNullOrEmpty(text))
            {
                return false;
            }

            CloseBracket();
            if (_mode == VimMode.Insert)
            {
                return false;
            }

            foreach (char c in text)
            {
                if (_mode == VimMode.Insert)
                {
                    break;
                }

                if (c >= ' ' && c != '\u007f')
                {
                    Dispatch(c);
                }
            }

            Publish();
            return true;
        }

        // Handles a key that is not typed text. It returns whether the engine used the key; if not, the editor should.
        internal bool HandleKey(VimKey key)
        {
            if (_doc == null)
            {
                return false;
            }

            CloseBracket();
            if (_ignoring != Ignoring.None && _mode != VimMode.Insert)
            {
                if (key == VimKey.Escape || (key == VimKey.Enter && _ignoring == Ignoring.Line))
                {
                    ClearPending();
                }

                return true;
            }

            bool handled = true;
            switch (_mode)
            {
                case VimMode.Insert:
                    if (key == VimKey.Escape)
                    {
                        LeaveInsert();
                    }
                    else
                    {
                        handled = false;
                    }

                    break;
                case VimMode.Normal:
                    NormalKey(key);
                    break;
                default:
                    VisualKey(key);
                    break;
            }

            Publish();
            return handled;
        }

        private bool IsVisual => _mode is VimMode.Visual or VimMode.VisualLine;

        private bool ReadOnly => _isReadOnly();

        private void Publish()
        {
            if (_doc != null)
            {
                _lastOffset = OffsetOf(_cur);
            }

            if (_reportedMode != _mode)
            {
                _reportedMode = _mode;
                ModeChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        // Anything that changes the text but is not the engine's own edit (typing, the host replacing the text) can leave
        // the remembered positions and a half-typed command meaningless.
        private void OnDocumentChanged(object sender, DocumentChangeEventArgs e)
        {
            _edits++;
            if (_undoing)
            {
                _minChanged = Math.Min(_minChanged, e.Offset);
            }

            if (_busy)
            {
                return;
            }

            if (!_bracketOpen)
            {
                // A change nobody told the engine about (Ctrl+Z, the host replacing the text, a completion) ends the run of
                // typing that Insert mode was joining into one undo step.
                InsertContinuesUndo = false;
                _insertStart = null;
            }

            ClearPending();
            if (IsVisual)
            {
                _mode = VimMode.Normal;
            }

            _cur = PosAt(Math.Clamp(_lastOffset, 0, _doc.TextLength));
            if (_mode == VimMode.Normal)
            {
                ClampNormal();
            }

            _wantStale = true;
        }

        private void ClearPending()
        {
            _op = '\0';
            _opCount = 0;
            _count = 0;
            _gPending = false;
            _skipNext = false;
            _ignoring = Ignoring.None;
        }

        private void Cancel() => ClearPending();

        // The count typed before a command: 0 when none was typed. A count before an operator and one after it multiply.
        private int TotalCount()
        {
            long total = _opCount > 0 ? (_count > 0 ? (long)_opCount * _count : _opCount) : _count;
            return (int)Math.Min(total, MaxCount);
        }

        private int Count1() => Math.Max(1, TotalCount());

        private void Dispatch(char c)
        {
            if (_ignoring != Ignoring.None)
            {
                return;
            }

            if (_skipNext)
            {
                ClearPending();
                return;
            }

            if (_op == IgnoredOperator && c == _ignoredKey)
            {
                // The doubled form of an operator (gqq, g??, g@@) is the operator on the current line: nothing more is read.
                ClearPending();
                return;
            }

            if (_gPending)
            {
                _gPending = false;
                if (c == 'g')
                {
                    RunMotion('g');
                }
                else if (IsVisual)
                {
                    Cancel();
                }
                else if ("uU~?qw@=<>".Contains(c))
                {
                    IgnoredOperatorKey(c);
                }
                else
                {
                    Cancel();
                    if (c == 'i' || c == 'I' || c == 'R')
                    {
                        _ignoring = Ignoring.Text;
                    }
                }

                return;
            }

            if ((c >= '1' && c <= '9') || (c == '0' && _count > 0))
            {
                _count = Math.Min(MaxCount, (_count * 10) + (c - '0'));
                return;
            }

            if (IsVisual)
            {
                DispatchVisual(c);
            }
            else
            {
                DispatchNormal(c);
            }
        }

        private void DispatchNormal(char c)
        {
            switch (c)
            {
                case 'g':
                    _gPending = true;
                    break;
                case 'd':
                case 'c':
                case 'y':
                    Operator(c);
                    break;
                case 'x':
                    Transform('d', 'l');
                    break;
                case 'D':
                    Transform('d', '$');
                    break;
                case 'C':
                    Transform('c', '$');
                    break;
                case 'h':
                case 'j':
                case 'k':
                case 'l':
                case 'w':
                case 'b':
                case 'e':
                case '0':
                case '^':
                case '$':
                case 'G':
                case ' ':
                    RunMotion(c);
                    break;
                case 'p':
                case 'P':
                    Put(c == 'P');
                    break;
                case 'u':
                    UndoRedo(undo: true);
                    break;
                case 'J':
                    JoinLines();
                    break;
                case 'i':
                case 'a':
                case 'I':
                case 'A':
                    Insert(c);
                    break;
                case 'o':
                case 'O':
                    OpenLine(below: c == 'o');
                    break;
                case 'v':
                    StartVisual(VimMode.Visual);
                    break;
                case 'V':
                    StartVisual(VimMode.VisualLine);
                    break;
                case '<':
                case '>':
                case '=':
                case '!':
                    IgnoredOperatorKey(c);
                    break;
                default:
                    Ignore(c);
                    break;
            }
        }

        private void DispatchVisual(char c)
        {
            switch (c)
            {
                case 'v':
                    if (_mode == VimMode.Visual)
                    {
                        ExitVisual(keepWant: true);
                    }
                    else
                    {
                        _mode = VimMode.Visual;
                    }

                    ClearPending();
                    break;
                case 'V':
                    if (_mode == VimMode.VisualLine)
                    {
                        ExitVisual(keepWant: true);
                    }
                    else
                    {
                        _mode = VimMode.VisualLine;
                    }

                    ClearPending();
                    break;
                case 'd':
                case 'x':
                    VisualOperator('d');
                    break;
                case 'c':
                    VisualOperator('c');
                    break;
                case 'y':
                    VisualOperator('y');
                    break;
                case '>':
                case '<':
                    VisualShift(right: c == '>');
                    break;
                case ':':
                    VisualColon();
                    break;
                case 'g':
                    _gPending = true;
                    break;
                case 'h':
                case 'j':
                case 'k':
                case 'l':
                case 'w':
                case 'b':
                case 'e':
                case '0':
                case '^':
                case '$':
                case 'G':
                    RunMotion(c);
                    break;
                default:
                    Ignore(c);
                    break;
            }
        }

        // ":" in Visual mode is an operator in Vim: it ends Visual mode with the caret at the start of the selection, and
        // then reads a command line. There is none here, so what is typed up to Enter or Esc is ignored.
        private void VisualColon()
        {
            ClearPending();
            Pos a = _mode == VimMode.VisualLine ? new Pos(_anchor.Line, 0) : _anchor;
            _cur = Lt(a, _cur) ? a : _cur;
            _mode = VimMode.Normal;
            ClampNormal();
            _wantStale = true;
            _ignoring = Ignoring.Line;
        }

        // A key with no command here. It does nothing, but it takes along what the Vim command would have read, so that
        // those characters do not run as commands: the next character for the commands in PrefixKeys (and for i and a in
        // Visual mode, where they start a text object), and the text typed for a command line or for s, S and R.
        private void Ignore(char c)
        {
            Cancel();
            if (c == ':' || c == '/' || c == '?')
            {
                _ignoring = Ignoring.Line;
            }
            else if (c == 's' || c == 'S' || c == 'R')
            {
                _ignoring = Ignoring.Text;
            }
            else
            {
                _skipNext = PrefixKeys.Contains(c) || (IsVisual && (c == 'i' || c == 'a'));
            }
        }

        private void NormalKey(VimKey key)
        {
            switch (key)
            {
                case VimKey.Enter:
                    RunMotion('\r');
                    break;
                case VimKey.Backspace:
                    RunMotion('\b');
                    break;
                case VimKey.Delete:
                    if (_count > 0)
                    {
                        // Like Vim, Delete takes back the last digit of a count that is being typed.
                        _count /= 10;
                    }
                    else
                    {
                        Transform('d', 'l');
                    }

                    break;
                case VimKey.Redo:
                    UndoRedo(undo: false);
                    break;
                default:
                    Cancel();
                    break;
            }
        }

        private void VisualKey(VimKey key)
        {
            switch (key)
            {
                case VimKey.Escape:
                    ExitVisual();
                    ClearPending();
                    break;
                case VimKey.Delete:
                    if (_count > 0)
                    {
                        _count /= 10;
                    }
                    else
                    {
                        VisualOperator('d');
                    }

                    break;
                default:
                    Cancel();
                    break;
            }
        }

        private void StartVisual(VimMode mode)
        {
            if (_op != '\0')
            {
                Cancel();
                return;
            }

            ClearPending();
            _anchor = _cur;
            _mode = mode;
        }

        // Esc reads the want column again from where the caret lands. Pressing v or V again keeps the column the caret had,
        // which is the one past the last character when Visual mode had moved onto it.
        private void ExitVisual(bool keepWant = false)
        {
            if (keepWant)
            {
                EnsureWant();
            }

            _mode = VimMode.Normal;
            ClampNormal();
            _wantStale = !keepWant;
        }

        // Entering Insert mode with i, a, I or A. A count would repeat the typed text in Vim; here it is ignored.
        private void Insert(char c)
        {
            if (_op != '\0' || ReadOnly)
            {
                // After an operator, i and a start a text object (diw), which is not supported: its character is ignored.
                bool textObject = _op != '\0' && (c == 'i' || c == 'a');
                Cancel();
                _skipNext = textObject;
                return;
            }

            ClearPending();
            switch (c)
            {
                case 'a':
                    _cur = new Pos(_cur.Line, _cur.Col + CharLenAt(_cur));
                    break;
                case 'I':
                    _cur = new Pos(_cur.Line, FirstNonBlank(_cur.Line, fix: false));
                    break;
                case 'A':
                    _cur = new Pos(_cur.Line, Len(_cur.Line));
                    break;
            }

            _modified = false;
            EnterInsert();
        }

        private void EnterInsert(Pos? commandStart = null)
        {
            _mode = VimMode.Insert;
            InsertContinuesUndo = _modified;
            _insertStart = _modified ? null : commandStart;
            _wantStale = true;
        }

        private void LeaveInsert()
        {
            int indentColumn = -1;
            if (_indentEdits == _edits && _indentLine <= _doc.LineCount)
            {
                // The auto-indent was not used: take the white space away again, as part of the same undo step.
                DocumentLine line = Ln(_indentLine);
                if (line.Length > 0 && IsAllWhite(line))
                {
                    int from = line.Offset;
                    int length = line.Length;
                    indentColumn = _cur.Col;
                    _cur = new Pos(_indentLine, 0);
                    if (InsertContinuesUndo)
                    {
                        ContinuedRun(() => Remove(from, length));
                    }
                    else
                    {
                        Run(_cur, () => Remove(from, length));
                    }
                }
            }

            _indentEdits = -1;
            InsertContinuesUndo = false;
            if (_cur.Line > _doc.LineCount)
            {
                _cur = new Pos(_doc.LineCount, 0);
            }

            if (_cur.Col > 0)
            {
                _cur = new Pos(_cur.Line, _cur.Col - CharLenBefore(_cur));
            }

            _mode = VimMode.Normal;
            ClampNormal();
            ClearPending();
            if (indentColumn >= 0)
            {
                // Like Vim, up and down moves keep aiming for the column after the indent that was taken away.
                _want = indentColumn;
                _wantStale = false;
            }
            else
            {
                _wantStale = true;
            }
        }

        private void Operator(char op)
        {
            if (_op == '\0')
            {
                _op = op;
                _opCount = _count;
                _count = 0;
                return;
            }

            if (_op == op)
            {
                LineOperator();
                return;
            }

            Cancel();
        }

        // The key an operator that is not supported ended with; the same key again is its doubled form.
        private void IgnoredOperatorKey(char key)
        {
            _ignoredKey = key;
            Operator(IgnoredOperator);
        }

        // x, D and C are dl, d$ and c$.
        private void Transform(char op, char motion)
        {
            if (_op != '\0')
            {
                Cancel();
                return;
            }

            _op = op;
            _opCount = _count;
            _count = 0;
            RunMotion(motion);
        }

        // dd, cc and yy.
        private void LineOperator()
        {
            char op = _op;
            int count1 = Count1();
            ClearPending();
            if (op == IgnoredOperator || (op != 'y' && ReadOnly))
            {
                return;
            }

            Pos start = _cur;
            if (!CursorDown(count1 - 1, visual: false))
            {
                return;
            }

            if (op != 'y')
            {
                BeginLine(white: true, fix: true);
            }

            ApplyOperator(op, start, linewise: true, inclusive: false);
        }

        // The count on a Visual-mode shift is how many shifts to make.
        private void VisualShift(bool right)
        {
            int amount = Count1();
            ClearPending();
            if (ReadOnly)
            {
                ExitVisual();
                return;
            }

            int first = Math.Min(_anchor.Line, _cur.Line);
            int last = Math.Max(_anchor.Line, _cur.Line);
            Pos a = _mode == VimMode.VisualLine ? new Pos(_anchor.Line, 0) : _anchor;
            Pos s = Lt(a, _cur) ? a : _cur;
            _mode = VimMode.Normal;
            Run(s, () => ShiftLines(first, last, right, amount));
        }

        private void VisualOperator(char op)
        {
            ClearPending();
            if (op != 'y' && ReadOnly)
            {
                ExitVisual();
                return;
            }

            bool lines = _mode == VimMode.VisualLine;
            Pos a = lines ? new Pos(_anchor.Line, 0) : _anchor;
            Pos s = Lt(a, _cur) ? a : _cur;
            Pos e = Lt(a, _cur) ? _cur : a;
            bool inclusive = true;
            if (!lines && AtNul(e))
            {
                // The selection includes the line break: it ends at the start of the next line, which is not included.
                inclusive = false;
                if (e.Line < _doc.LineCount)
                {
                    e = new Pos(e.Line + 1, 0);
                }
            }

            _cur = s;
            _mode = VimMode.Normal;
            if (op == 'y')
            {
                Operate(op, s, e, lines, inclusive, visual: true);
            }
            else
            {
                Run(s, () => Operate(op, s, e, lines, inclusive, visual: true));
            }
        }

        private static bool Lt(Pos a, Pos b) => a.Line < b.Line || (a.Line == b.Line && a.Col < b.Col);
    }
}
