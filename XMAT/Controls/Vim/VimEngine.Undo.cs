// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using ICSharpCode.AvalonEdit.Document;

namespace XMAT
{
    // Undo and redo. Every command that changes text is one undo step, and an Insert-mode session is one together with the
    // command that began it ("cw", the typing, and Esc undo as a whole). Vim also decides where the caret goes after an
    // undo or a redo; AvalonEdit does not, so each step carries a marker that remembers that place.
    internal sealed partial class VimEngine
    {
        private static readonly ConditionalWeakTable<TextDocument, CaretSink> Sinks = new();

        // Where the caret goes after the undo or redo that just ran. It belongs to the document, not to an engine, so that
        // an undo step does not keep an engine alive.
        private sealed class CaretSink
        {
            internal bool Has;
            internal Pos Caret;
        }

        // An undo step that changes no text. Undoing or redoing the step it is part of hands its position to the sink.
        private sealed class CaretMarker : IUndoableOperation
        {
            private readonly CaretSink _sink;
            private readonly Pos _pos;

            internal CaretMarker(CaretSink sink, Pos pos)
            {
                _sink = sink;
                _pos = pos;
            }

            public void Undo() => Report();

            public void Redo() => Report();

            private void Report()
            {
                _sink.Has = true;
                _sink.Caret = _pos;
            }
        }

        private CaretSink Sink => Sinks.GetValue(_doc, static _ => new CaretSink());

        // Runs the body, which changes text, as one undo step. Vim puts the caret back at undoCaret after an undo or a
        // redo of it. The marker is pushed first, so that on undo it is the last to run, when the text is as it was.
        private void Run(Pos undoCaret, Action body)
        {
            CloseBracket();
            _modified = false;
            bool wasBusy = _busy;
            _busy = true;
            try
            {
                using (_doc.RunUpdate())
                {
                    _doc.UndoStack.PushOptional(new CaretMarker(Sink, undoCaret));
                    body();
                }
            }
            finally
            {
                _busy = wasBusy;
            }

            _wantStale = true;
        }

        // Like Run, but the change joins the undo step on top of the stack instead of starting its own.
        private void ContinuedRun(Action body)
        {
            UndoStack stack = _doc.UndoStack;
            bool wasBusy = _busy;
            _busy = true;
            stack.StartContinuedUndoGroup();
            try
            {
                using (_doc.RunUpdate())
                {
                    body();
                }
            }
            finally
            {
                stack.EndUndoGroup();
                _busy = wasBusy;
            }
        }

        private void Remove(int offset, int length)
        {
            if (length > 0)
            {
                _doc.Remove(offset, length);
                _modified = true;
            }
        }

        private void InsertAt(int offset, string text)
        {
            if (text.Length > 0)
            {
                _doc.Insert(offset, text);
                _modified = true;
            }
        }

        private void ReplaceRange(int offset, int length, string text)
        {
            if (length > 0 || text.Length > 0)
            {
                _doc.Replace(offset, length, text);
                _modified = true;
            }
        }

        // In Insert mode the editor makes the changes: typing, Backspace, Enter, paste. AvalonEdit would give each its own
        // undo step. The editor calls these two around each change, so that all of them join one step, together with the
        // command that began the session.
        internal void BeginInsertEdit()
        {
            if (_doc == null || _mode != VimMode.Insert)
            {
                return;
            }

            CloseBracket();
            UndoStack stack = _doc.UndoStack;
            if (InsertContinuesUndo)
            {
                stack.StartContinuedUndoGroup();
            }
            else
            {
                stack.StartUndoGroup();
                stack.PushOptional(new CaretMarker(Sink, _insertStart ?? _cur));
            }

            _bracketDoc = _doc;
            _bracketEdits = _edits;
            _bracketOpen = true;
        }

        internal void EndInsertEdit() => CloseBracket();

        // The caret moved by itself (an arrow key, the mouse): what is typed next is a new undo step.
        internal void ResetUndoContinuation()
        {
            CloseBracket();
            InsertContinuesUndo = false;
            _insertStart = null;
            _indentEdits = -1;
        }

        // Ends the undo group an Insert-mode change opened. A bracket that changed nothing leaves the next change free to
        // start its own step.
        private void CloseBracket()
        {
            if (!_bracketOpen)
            {
                return;
            }

            _bracketOpen = false;
            TextDocument doc = _bracketDoc;
            _bracketDoc = null;
            doc.UndoStack.EndUndoGroup();
            if (_edits != _bracketEdits)
            {
                InsertContinuesUndo = true;
                _insertStart = null;
            }
        }

        // u and Ctrl+R, once for each of the count. The caret goes where Vim puts it: at the place the last undone or
        // redone step began. A step the engine did not make (the editor's own typing from before Vim was turned on) has no
        // such place; the caret goes to its first changed character.
        private void UndoRedo(bool undo)
        {
            int count = Count1();
            bool pending = _op != '\0';
            ClearPending();
            if (pending || ReadOnly)
            {
                return;
            }

            CloseBracket();
            UndoStack stack = _doc.UndoStack;
            CaretSink sink = Sink;
            sink.Has = false;
            int editsBefore = _edits;
            _minChanged = int.MaxValue;
            bool wasBusy = _busy;
            _busy = true;
            _undoing = true;
            try
            {
                for (int i = 0; i < count && (undo ? stack.CanUndo : stack.CanRedo); i++)
                {
                    if (undo)
                    {
                        stack.Undo();
                    }
                    else
                    {
                        stack.Redo();
                    }
                }
            }
            finally
            {
                _busy = wasBusy;
                _undoing = false;
            }

            // Vim reads the want column again from the caret after u and Ctrl+R even when there was nothing to undo.
            _wantStale = true;
            if (_edits == editsBefore)
            {
                return;
            }

            Pos target = sink.Has ? sink.Caret : PosAt(_minChanged);
            if (target.Line > _doc.LineCount)
            {
                // Vim moves a place beyond the last line onto that line, at its first non-blank.
                _cur = new Pos(_doc.LineCount, 0);
                BeginLine(white: true, fix: true);
            }
            else
            {
                _cur = target;
            }

            ClampNormal();
        }
    }
}
