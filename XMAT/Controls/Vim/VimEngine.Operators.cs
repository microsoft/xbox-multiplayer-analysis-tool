// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using ICSharpCode.AvalonEdit.Document;

namespace XMAT
{
    // The commands that change text: the operators d, c and y over a motion or a Visual selection, put, join, open line
    // and the Visual-mode shifts. Each one is a single undo step.
    internal sealed partial class VimEngine
    {
        // A shift never makes an indent wider than this, so that a huge count cannot ask for gigabytes of spaces.
        private const int MaxIndentColumns = 4096;

        private string NewLineAt(int line) => _doc.LineCount > 1 ? TextUtilities.GetNewLineFromDocument(_doc, line) : NewLine;

        private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

        // Turns the text between where an operator started and where its motion ended into the range the operator acts
        // on, as Vim's do_pending_operator does.
        private void ApplyOperator(char op, Pos origin, bool linewise, bool inclusive)
        {
            Pos s = origin;
            Pos e = _cur;
            if (Lt(e, s))
            {
                (s, e) = (e, s);
            }

            _cur = s;
            if (!linewise && !inclusive && e.Col == 0 && e.Line > s.Line)
            {
                // A range that ends in the first column of a line stops at the end of the line before; if it also starts
                // in the indent, it is whole lines.
                e = new Pos(e.Line - 1, 0);
                if (InIndent(s))
                {
                    linewise = true;
                }
                else
                {
                    int len = Len(e.Line);
                    e = new Pos(e.Line, len);
                    if (len > 0)
                    {
                        e = new Pos(e.Line, len - CharLenBefore(e));
                        inclusive = true;
                    }
                }
            }

            if (op == 'y')
            {
                Operate(op, s, e, linewise, inclusive, visual: false);
            }
            else
            {
                Run(s, () => Operate(op, s, e, linewise, inclusive, visual: false));
            }
        }

        // Applies d, c or y to the text from s to e (in document order). Inclusive ranges include the character at e.
        private void Operate(char op, Pos s, Pos e, bool linewise, bool inclusive, bool visual)
        {
            _wantStale = true;
            if (linewise)
            {
                OperateLines(op, s, e);
                return;
            }

            int startOff = OffsetOf(s);
            int endOff = OffsetOf(e) + (inclusive ? CharLenAt(e) : 0);
            if (op == 'd' && !visual && e.Line > s.Line)
            {
                // A delete over several lines that starts in the indent and ends at the end of a line takes whole lines.
                DocumentLine endLine = Ln(e.Line);
                int after = e.Col + (e.Col < endLine.Length && inclusive ? CharLenAt(e) : 0);
                while (after < endLine.Length && IsBlank(_doc.GetCharAt(endLine.Offset + after)))
                {
                    after++;
                }

                if (after >= endLine.Length && InIndent(s))
                {
                    OperateLines(op, s, e);
                    return;
                }
            }

            bool empty = (!inclusive || (op == 'y' && AtNul(e))) && s == e;
            switch (op)
            {
                case 'y':
                    Yank(startOff, endOff);
                    _cur = s;
                    ClampNormal();
                    break;
                case 'd':
                    // Nothing is deleted, and the register is left alone, from an empty range or an empty line.
                    if (!empty && !(s.Line == e.Line && Len(s.Line) == 0))
                    {
                        Yank(startOff, endOff);
                        Remove(startOff, endOff - startOff);
                        _cur = PosAt(startOff);
                    }
                    else
                    {
                        _cur = s;
                    }

                    ClampNormal();
                    break;
                case 'c':
                    if (!empty)
                    {
                        Yank(startOff, endOff);
                        Remove(startOff, endOff - startOff);
                    }

                    _cur = PosAt(startOff);
                    EnterInsert(s);
                    break;
            }
        }

        private void OperateLines(char op, Pos s, Pos e)
        {
            int first = s.Line;
            int last = e.Line;
            switch (op)
            {
                case 'y':
                    YankLines(first, last);
                    _cur = s;
                    ClampNormal();
                    break;
                case 'd':
                    {
                        YankLines(first, last);
                        RemoveLines(first, last);
                        int line = Math.Min(first, _doc.LineCount);
                        _cur = new Pos(line, FirstNonBlank(line, fix: true));
                    }

                    break;
                case 'c':
                    {
                        // The lines are replaced by one empty line that keeps the indent of the first.
                        YankLines(first, last);
                        IndentColumns(first, out int indent);
                        int from = Ln(first).Offset + indent;
                        Remove(from, Ln(last).EndOffset - from);
                        _cur = new Pos(first, indent);
                        _indentLine = first;
                        _indentEdits = indent > 0 ? _edits : -1;
                        EnterInsert(s);
                    }

                    break;
            }
        }

        private void Yank(int startOff, int endOff)
        {
            _register = Normalize(_doc.GetText(startOff, Math.Max(0, endOff - startOff)));
            _registerLines = false;
        }

        private void YankLines(int first, int last)
        {
            DocumentLine a = Ln(first);
            DocumentLine b = Ln(last);
            _register = Normalize(_doc.GetText(a.Offset, b.EndOffset - a.Offset)) + "\n";
            _registerLines = true;
        }

        // Removes whole lines with one of their line breaks. Taking the last line takes the break before it instead.
        private void RemoveLines(int first, int last)
        {
            DocumentLine a = Ln(first);
            DocumentLine b = Ln(last);
            if (last < _doc.LineCount)
            {
                Remove(a.Offset, b.EndOffset + b.DelimiterLength - a.Offset);
            }
            else if (first > 1)
            {
                int from = a.PreviousLine.EndOffset;
                Remove(from, b.EndOffset - from);
            }
            else
            {
                Remove(0, _doc.TextLength);
            }
        }

        // p and P. Lines go below or above the current line; other text goes after or at the caret.
        private void Put(bool before)
        {
            if (_op != '\0')
            {
                Cancel();
                return;
            }

            int count = Count1();
            ClearPending();
            if (ReadOnly || string.IsNullOrEmpty(_register))
            {
                return;
            }

            Pos u = _cur;
            DocumentLine line = Ln(u.Line);
            string nl = NewLineAt(u.Line);
            string unit = _register.Replace("\n", nl);
            if ((long)unit.Length * count > MaxPasteLength)
            {
                return;
            }

            var repeated = new StringBuilder(unit.Length * count);
            for (int i = 0; i < count; i++)
            {
                repeated.Append(unit);
            }

            string text = repeated.ToString();
            if (_registerLines)
            {
                int firstNew = before ? u.Line : u.Line + 1;
                int at = before ? line.Offset : line.EndOffset + line.DelimiterLength;
                bool atEnd = !before && u.Line == _doc.LineCount;
                if (atEnd)
                {
                    // Below the last line there is no line break to follow; the first pasted line starts with its own.
                    at = line.EndOffset;
                    text = string.Concat(nl, text.AsSpan(0, text.Length - nl.Length));
                }

                Run(u, () =>
                {
                    InsertAt(at, text);
                    _cur = new Pos(firstNew, FirstNonBlank(firstNew, fix: true));
                });
                return;
            }

            int offset = OffsetOf(u) + (before ? 0 : CharLenAt(u));
            bool multiLine = _register.Contains('\n');
            Run(u, () =>
            {
                InsertAt(offset, text);
                if (multiLine)
                {
                    _cur = PosAt(offset);
                    ClampNormal();
                }
                else
                {
                    Pos end = PosAt(offset + text.Length);
                    _cur = new Pos(end.Line, end.Col - CharLenBefore(end));
                }
            });
        }

        // J: joins the line with the ones after it, putting one space between them unless the text there already has white
        // space or starts with ")". The caret lands on the join.
        private void JoinLines()
        {
            if (_op != '\0')
            {
                Cancel();
                return;
            }

            long count = Math.Max(2, TotalCount());
            ClearPending();
            if (ReadOnly)
            {
                return;
            }

            int lineNo = _cur.Line;
            if (lineNo + count - 1 > _doc.LineCount)
            {
                if (count <= 2)
                {
                    return;
                }

                count = _doc.LineCount - lineNo + 1;
            }

            if (count < 2)
            {
                // A count past the end on the last line joins it with nothing: the text stays and the caret goes to the
                // start of the line.
                _cur = new Pos(lineNo, 0);
                _wantStale = true;
                return;
            }

            DocumentLine first = Ln(lineNo);
            int size = first.Length;
            int joinCol = size;
            char previousEnd = size > 0 ? _doc.GetCharAt(first.EndOffset - 1) : '\0';
            var tail = new StringBuilder();
            for (int t = 1; t < count; t++)
            {
                DocumentLine next = Ln(lineNo + t);
                string text = _doc.GetText(next.Offset, next.Length);
                int skip = 0;
                while (skip < text.Length && IsBlank(text[skip]))
                {
                    skip++;
                }

                text = text.Substring(skip);
                int spaces = text.Length > 0 && text[0] != ')' && size != 0 && previousEnd != '\t' && previousEnd != ' ' ? 1 : 0;
                joinCol = size;
                size += spaces + text.Length;
                tail.Append(' ', spaces).Append(text);
                previousEnd = text.Length > 0 ? text[text.Length - 1] : '\0';
            }

            int from = first.EndOffset;
            int length = Ln(lineNo + (int)count - 1).EndOffset - from;
            string joined = tail.ToString();
            Run(_cur, () =>
            {
                ReplaceRange(from, length, joined);
                _cur = new Pos(lineNo, joinCol);
                ClampNormal();
            });
        }

        // o and O: a new line with the indent of the current one, then Insert mode on it.
        private void OpenLine(bool below)
        {
            if (_op != '\0' || ReadOnly)
            {
                Cancel();
                return;
            }

            ClearPending();
            Pos u = _cur;
            DocumentLine line = Ln(u.Line);
            string indent = new string(' ', Math.Min(IndentColumns(u.Line, out _), MaxIndentColumns));
            string nl = NewLineAt(u.Line);
            int at = below ? line.EndOffset : line.Offset;
            int newLine = below ? u.Line + 1 : u.Line;
            Run(u, () =>
            {
                InsertAt(at, below ? nl + indent : indent + nl);
                _cur = new Pos(newLine, indent.Length);
                _indentLine = newLine;
                _indentEdits = indent.Length > 0 ? _edits : -1;
            });
            EnterInsert();
        }

        // Shifts lines left or right by "amount" indent widths. The indent is rewritten as spaces; empty lines stay empty.
        private void ShiftLines(int first, int last, bool right, int amount)
        {
            long step = (long)IndentWidth * amount;
            for (int n = first; n <= last; n++)
            {
                DocumentLine line = Ln(n);
                if (line.Length == 0)
                {
                    continue;
                }

                int columns = IndentColumns(n, out int chars);
                long target = right ? Math.Min(columns + step, Math.Max(columns, MaxIndentColumns)) : Math.Max(0, columns - step);
                string indent = new string(' ', (int)target);
                if (chars != indent.Length || _doc.GetText(line.Offset, chars) != indent)
                {
                    ReplaceRange(line.Offset, chars, indent);
                }
            }

            _cur = new Pos(first, FirstNonBlank(first, fix: true));
        }
    }
}
