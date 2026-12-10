// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows.Documents;
using ICSharpCode.AvalonEdit.Document;

namespace XMAT.Tests
{
    // A document with a VimEngine over it, driven in the notation the Vim tests use: "|" in a text marks the caret (it is
    // never part of a document), "\n" separates lines, and keys are characters plus <Esc> <CR> <BS> <Del> <Tab> <C-r> <C-[>.
    // While the engine is in Insert mode the session plays the editor: it makes the edit the key would make and brackets it
    // for undo the way VimInputHandler does.
    internal sealed class VimSession : IDisposable
    {
        private static readonly string[] Special = { "<Esc>", "<CR>", "<BS>", "<Del>", "<Tab>", "<C-r>", "<C-[>" };

        private readonly string _newLine;
        private int _caret;

        internal VimSession(string marked, string newLine = "\n", bool readOnly = false)
        {
            _newLine = newLine;
            int bar = marked.IndexOf('|');
            string text = marked.Replace("|", string.Empty).Replace("\n", newLine);
            _caret = bar < 0 ? 0 : marked.Substring(0, bar).Replace("\n", newLine).Length;
            ReadOnly = readOnly;
            Document = new TextDocument(text);
            Engine = new VimEngine(Document, () => ReadOnly) { NewLine = newLine };
            Engine.CaretOffset = _caret;
            _caret = Engine.CaretOffset;
        }

        internal TextDocument Document { get; }

        internal VimEngine Engine { get; }

        internal bool ReadOnly { get; set; }

        // The text with "|" where the caret is. The caret is the editor's, which is the engine's except while Visual mode
        // shows a selection.
        internal string Marked => Document.Text.Insert(Math.Clamp(_caret, 0, Document.TextLength), "|");

        internal VimSession Keys(string keys)
        {
            foreach (string token in Tokens(keys))
            {
                Press(token);
            }

            return this;
        }

        // Vim runs the keys of a test with an Esc at the end when it is not in Normal mode; so do the tests.
        internal VimSession Finish()
        {
            if (Engine.Mode != VimMode.Normal)
            {
                Press("<Esc>");
            }

            return this;
        }

        // Moves the caret the way the editor does on its own, such as a click or an arrow key.
        internal VimSession MoveCaret(int offset)
        {
            _caret = offset;
            Engine.CaretOffset = offset;
            Engine.ResetUndoContinuation();
            _caret = Engine.CaretOffset;
            return this;
        }

        // Selects text the way the mouse does.
        internal VimSession Select(int anchor, int caret)
        {
            Engine.BeginVisual(anchor, caret);
            _caret = Engine.CaretOffset;
            return this;
        }

        // What Ctrl+Z does.
        internal VimSession StockUndo()
        {
            if (Document.UndoStack.CanUndo)
            {
                Document.UndoStack.Undo();
            }

            _caret = Engine.CaretOffset;
            return this;
        }

        // How many undo steps the document has, found by undoing them all.
        internal int UndoSteps()
        {
            int steps = 0;
            while (Document.UndoStack.CanUndo)
            {
                Document.UndoStack.Undo();
                steps++;
            }

            return steps;
        }

        public void Dispose() => Engine.Dispose();

        private static IEnumerable<string> Tokens(string keys)
        {
            int i = 0;
            while (i < keys.Length)
            {
                string special = Special.FirstOrDefault(s => string.CompareOrdinal(keys, i, s, 0, s.Length) == 0);
                int length = special != null ? special.Length : (char.IsHighSurrogate(keys[i]) && i + 1 < keys.Length ? 2 : 1);
                yield return keys.Substring(i, length);
                i += length;
            }
        }

        private void Press(string token)
        {
            Engine.CaretOffset = _caret;
            switch (token)
            {
                case "<Esc>":
                case "<C-[>":
                    Engine.HandleKey(VimKey.Escape);
                    break;
                case "<C-r>":
                    Engine.HandleKey(VimKey.Redo);
                    break;
                case "<CR>":
                    if (!Engine.HandleKey(VimKey.Enter))
                    {
                        Edit(Enter);
                    }

                    break;
                case "<BS>":
                    if (!Engine.HandleKey(VimKey.Backspace))
                    {
                        Edit(Backspace);
                    }

                    break;
                case "<Del>":
                    if (!Engine.HandleKey(VimKey.Delete))
                    {
                        Edit(Delete);
                    }

                    break;
                case "<Tab>":
                    if (!Engine.HandleKey(VimKey.Tab))
                    {
                        Edit(Tab);
                    }

                    break;
                default:
                    if (!Engine.HandleText(token))
                    {
                        Edit(caret =>
                        {
                            Document.Insert(caret, token);
                            return caret + token.Length;
                        });
                    }

                    break;
            }

            _caret = Engine.CaretOffset;
        }

        // One edit the editor makes while the engine is in Insert mode: the engine is told where the caret is, the edit is
        // bracketed for undo, and the caret the edit leaves behind is passed back.
        private void Edit(Func<int, int> edit)
        {
            Engine.CaretOffset = _caret;
            Engine.BeginInsertEdit();
            _caret = edit(_caret);
            Engine.EndInsertEdit();
            Engine.CaretOffset = _caret;
        }

        // What Enter does in AvalonEdit: the document's line ending (the session's own for a one-line document, as the
        // engine does), then the previous line's indentation.
        private int Enter(int caret)
        {
            int lineNumber = Document.GetLineByOffset(caret).LineNumber;
            string newLine = Document.LineCount > 1 ? TextUtilities.GetNewLineFromDocument(Document, lineNumber) : _newLine;
            using (Document.RunUpdate())
            {
                Document.Insert(caret, newLine);
                caret += newLine.Length;
                DocumentLine previous = Document.GetLineByOffset(caret).PreviousLine;
                string indent = LeadingWhite(previous.Offset, previous.Length);
                DocumentLine line = Document.GetLineByOffset(caret);
                int existing = LeadingWhite(line.Offset, line.Length).Length;
                Document.Replace(caret, existing, indent);
                return caret + indent.Length;
            }
        }

        // Backspace and Delete across a line break remove the whole delimiter, as the editor does: it never puts the caret
        // between the two characters of "\r\n".
        private int Backspace(int caret)
        {
            DocumentLine line = Document.GetLineByOffset(caret);
            if (caret == line.Offset)
            {
                DocumentLine previous = line.PreviousLine;
                if (previous == null)
                {
                    return caret;
                }

                int joinAt = previous.EndOffset;
                Document.Remove(joinAt, caret - joinAt);
                return joinAt;
            }

            int start = TextUtilities.GetNextCaretPosition(Document, caret, LogicalDirection.Backward, CaretPositioningMode.Normal);
            Document.Remove(start, caret - start);
            return start;
        }

        private int Delete(int caret)
        {
            DocumentLine line = Document.GetLineByOffset(caret);
            if (caret == line.EndOffset)
            {
                if (line.NextLine != null)
                {
                    Document.Remove(caret, line.DelimiterLength);
                }

                return caret;
            }

            int end = TextUtilities.GetNextCaretPosition(Document, caret, LogicalDirection.Forward, CaretPositioningMode.Normal);
            Document.Remove(caret, end - caret);
            return caret;
        }

        // The Tab key with tabs converted to spaces: up to the next multiple of four columns.
        private int Tab(int caret)
        {
            int column = caret - Document.GetLineByOffset(caret).Offset;
            string spaces = new string(' ', 4 - (column % 4));
            Document.Insert(caret, spaces);
            return caret + spaces.Length;
        }

        private string LeadingWhite(int offset, int length)
        {
            string text = Document.GetText(offset, length);
            int count = 0;
            while (count < text.Length && text[count] is ' ' or '\t')
            {
                count++;
            }

            return text.Substring(0, count);
        }
    }
}
