// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using ICSharpCode.AvalonEdit.Document;

namespace XMAT
{
    // Positions, characters and cursor motions. The word motions are ports of Vim's fwd_word, end_word and bck_word, so
    // they stop in the same places, including on empty lines and at the end of the text.
    internal sealed partial class VimEngine
    {
        private DocumentLine Ln(int line) => _doc.GetLineByNumber(Math.Clamp(line, 1, _doc.LineCount));

        private int Len(int line) => Ln(line).Length;

        private int OffsetOf(Pos p)
        {
            DocumentLine line = Ln(p.Line);
            return line.Offset + Math.Clamp(p.Col, 0, line.Length);
        }

        private Pos PosAt(int offset)
        {
            offset = Math.Clamp(offset, 0, _doc.TextLength);
            DocumentLine line = _doc.GetLineByOffset(offset);
            return new Pos(line.LineNumber, Math.Min(offset - line.Offset, line.Length));
        }

        // The character at a position, or '\0' at the end of the line.
        private char CharAt(Pos p)
        {
            DocumentLine line = Ln(p.Line);
            return p.Col < line.Length ? _doc.GetCharAt(line.Offset + p.Col) : '\0';
        }

        private bool AtNul(Pos p) => p.Col >= Len(p.Line);

        // How many UTF-16 units the character at a position takes: 0 at the end of the line, 2 for a surrogate pair.
        private int CharLenAt(Pos p)
        {
            DocumentLine line = Ln(p.Line);
            if (p.Col >= line.Length)
            {
                return 0;
            }

            int offset = line.Offset + p.Col;
            return char.IsHighSurrogate(_doc.GetCharAt(offset)) && p.Col + 1 < line.Length && char.IsLowSurrogate(_doc.GetCharAt(offset + 1)) ? 2 : 1;
        }

        private int CharLenBefore(Pos p)
        {
            if (p.Col <= 0)
            {
                return 0;
            }

            DocumentLine line = Ln(p.Line);
            int col = Math.Min(p.Col, line.Length);
            return col >= 2 && char.IsLowSurrogate(_doc.GetCharAt(line.Offset + col - 1)) && char.IsHighSurrogate(_doc.GetCharAt(line.Offset + col - 2)) ? 2 : 1;
        }

        // A column in the middle of a surrogate pair moves to the start of the pair.
        private int Align(int line, int col)
        {
            DocumentLine l = Ln(line);
            col = Math.Clamp(col, 0, l.Length);
            if (col > 0 && col < l.Length && char.IsLowSurrogate(_doc.GetCharAt(l.Offset + col)) && char.IsHighSurrogate(_doc.GetCharAt(l.Offset + col - 1)))
            {
                col--;
            }

            return col;
        }

        // Normal mode never rests past the last character of a line.
        private void ClampNormal()
        {
            int line = Math.Clamp(_cur.Line, 1, _doc.LineCount);
            int len = Len(line);
            int col;
            if (len == 0)
            {
                col = 0;
            }
            else if (_cur.Col >= len)
            {
                col = len - CharLenBefore(new Pos(line, len));
            }
            else
            {
                col = Align(line, _cur.Col);
            }

            _cur = new Pos(line, col);
        }

        private static bool IsBlank(char c) => c == ' ' || c == '\t';

        private bool IsAllWhite(DocumentLine line)
        {
            for (int i = 0; i < line.Length; i++)
            {
                if (!IsBlank(_doc.GetCharAt(line.Offset + i)))
                {
                    return false;
                }
            }

            return true;
        }

        // The column of the first character that is not a blank. With fix, an all-blank line stops on its last character
        // instead of past it, as Vim's BL_FIX does.
        private int FirstNonBlank(int line, bool fix)
        {
            DocumentLine l = Ln(line);
            int col = 0;
            while (col < l.Length && IsBlank(_doc.GetCharAt(l.Offset + col)) && !(fix && col + 1 >= l.Length))
            {
                col++;
            }

            return col;
        }

        private void BeginLine(bool white, bool fix)
        {
            _cur = new Pos(_cur.Line, white ? FirstNonBlank(_cur.Line, fix) : 0);
            _wantStale = true;
        }

        // Whether a position is inside the leading blanks of its line, or right after them.
        private bool InIndent(Pos p)
        {
            DocumentLine line = Ln(p.Line);
            int white = 0;
            while (white < line.Length && IsBlank(_doc.GetCharAt(line.Offset + white)))
            {
                white++;
            }

            return white >= p.Col;
        }

        // The width of a line's leading blanks in columns, with tabs going to the next multiple of the indent width, and
        // how many characters they are. A line of only blanks counts all of them.
        private int IndentColumns(int line, out int chars)
        {
            DocumentLine l = Ln(line);
            int columns = 0;
            chars = 0;
            while (chars < l.Length)
            {
                char c = _doc.GetCharAt(l.Offset + chars);
                if (c == ' ')
                {
                    columns++;
                }
                else if (c == '\t')
                {
                    columns += IndentWidth - (columns % IndentWidth);
                }
                else
                {
                    break;
                }

                chars++;
            }

            return columns;
        }

        // The column to land on in a line when the caret wants column "want"; oneMore allows resting past the last
        // character, as Visual mode does.
        private int ColAdvance(int line, int want, bool oneMore)
        {
            int len = Len(line);
            if (len == 0)
            {
                return 0;
            }

            if (want >= len)
            {
                return oneMore ? len : len - CharLenBefore(new Pos(line, len));
            }

            return Align(line, want);
        }

        // Up and down moves keep the column the caret last had from a sideways move.
        private void EnsureWant()
        {
            if (_wantStale)
            {
                _want = _cur.Col;
                _wantStale = false;
            }
        }

        // Like Vim, a move down fails only when it would go nowhere: from the last line. Further than the last line stops
        // on the last line.
        private bool CursorDown(int n, bool visual)
        {
            if (n > 0 && _cur.Line >= _doc.LineCount)
            {
                return false;
            }

            EnsureWant();
            int line = (int)Math.Min((long)_cur.Line + n, _doc.LineCount);
            _cur = new Pos(line, ColAdvance(line, _want, visual));
            return true;
        }

        private bool CursorUp(int n, bool visual)
        {
            if (n > 0 && _cur.Line <= 1)
            {
                return false;
            }

            EnsureWant();
            int line = (int)Math.Max((long)_cur.Line - n, 1);
            _cur = new Pos(line, ColAdvance(line, _want, visual));
            return true;
        }

        private int CodePointAt(Pos p)
        {
            DocumentLine line = Ln(p.Line);
            if (p.Col >= line.Length)
            {
                return 0;
            }

            char c = _doc.GetCharAt(line.Offset + p.Col);
            if (char.IsHighSurrogate(c) && p.Col + 1 < line.Length)
            {
                char low = _doc.GetCharAt(line.Offset + p.Col + 1);
                if (char.IsLowSurrogate(low))
                {
                    return char.ConvertToUtf32(c, low);
                }
            }

            return c;
        }

        // The class of the character at a position, as Vim's cls(): 0 for white space (and the end of a line), 1 for
        // punctuation and symbols, 2 for letters, digits and "_", 3 for emoji. The classes of characters beyond Latin-1
        // come from their Unicode category, which is close to Vim's own table but not the same.
        private int Cls(Pos p)
        {
            int cp = CodePointAt(p);
            if (cp == 0 || cp == ' ' || cp == '\t' || cp == 0xA0 || cp == 0x200B)
            {
                return 0;
            }

            if (cp < 0x100)
            {
                bool word = (cp >= 'a' && cp <= 'z') || (cp >= 'A' && cp <= 'Z') || (cp >= '0' && cp <= '9') || cp == '_' || cp >= 0xC0;
                return word ? 2 : 1;
            }

            if (cp >= 0x1F000 && cp <= 0x1FAFF)
            {
                return 3;
            }

            switch (CharUnicodeInfo.GetUnicodeCategory(cp))
            {
                case UnicodeCategory.SpaceSeparator:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                    return 0;
                case UnicodeCategory.UppercaseLetter:
                case UnicodeCategory.LowercaseLetter:
                case UnicodeCategory.TitlecaseLetter:
                case UnicodeCategory.ModifierLetter:
                case UnicodeCategory.OtherLetter:
                case UnicodeCategory.NonSpacingMark:
                case UnicodeCategory.SpacingCombiningMark:
                case UnicodeCategory.EnclosingMark:
                case UnicodeCategory.DecimalDigitNumber:
                case UnicodeCategory.LetterNumber:
                case UnicodeCategory.OtherNumber:
                    return 2;
                default:
                    return 1;
            }
        }

        // Vim's inc(): one character forward. It returns 0 for a step inside the line, 2 for a step onto the end of the
        // line, 1 for a step onto the next line, and -1 (without moving) at the end of the text.
        private int Inc(ref Pos p)
        {
            DocumentLine line = Ln(p.Line);
            if (p.Col < line.Length)
            {
                p = new Pos(p.Line, p.Col + CharLenAt(p));
                return p.Col < line.Length ? 0 : 2;
            }

            if (p.Line < _doc.LineCount)
            {
                p = new Pos(p.Line + 1, 0);
                return 1;
            }

            return -1;
        }

        // Vim's dec(): one character back. A step off the start of a line lands past the end of the previous line.
        private int Dec(ref Pos p)
        {
            if (p.Col > 0)
            {
                p = new Pos(p.Line, p.Col - CharLenBefore(p));
                return 0;
            }

            if (p.Line > 1)
            {
                p = new Pos(p.Line - 1, Len(p.Line - 1));
                return 1;
            }

            return -1;
        }

        private bool SkipChars(int cls, bool forward)
        {
            while (Cls(_cur) == cls)
            {
                if ((forward ? Inc(ref _cur) : Dec(ref _cur)) == -1)
                {
                    return true;
                }
            }

            return false;
        }

        // Vim's fwd_word. With eol (an operator is pending), the last word of a line ends at the end of the line instead
        // of reaching the next one.
        private bool FwdWord(int count, bool eol)
        {
            while (--count >= 0)
            {
                int sclass = Cls(_cur);
                bool lastLine = _cur.Line == _doc.LineCount;
                int i = Inc(ref _cur);
                if (i == -1 || (i >= 1 && lastLine))
                {
                    return false;
                }

                if (i >= 1 && eol && count == 0)
                {
                    return true;
                }

                if (sclass != 0)
                {
                    while (Cls(_cur) == sclass)
                    {
                        i = Inc(ref _cur);
                        if (i == -1 || (i >= 1 && eol && count == 0))
                        {
                            return true;
                        }
                    }
                }

                while (Cls(_cur) == 0)
                {
                    if (_cur.Col == 0 && Len(_cur.Line) == 0)
                    {
                        break;
                    }

                    i = Inc(ref _cur);
                    if (i == -1 || (i >= 1 && eol && count == 0))
                    {
                        return true;
                    }
                }
            }

            return true;
        }

        // Vim's end_word. With stop, the first word is the one the caret is on even when the caret is at its end ("cw").
        private bool EndWord(int count, bool stop)
        {
            while (--count >= 0)
            {
                int sclass = Cls(_cur);
                if (Inc(ref _cur) == -1)
                {
                    return false;
                }

                if (Cls(_cur) == sclass && sclass != 0)
                {
                    if (SkipChars(sclass, forward: true))
                    {
                        return false;
                    }
                }
                else if (!stop || sclass == 0)
                {
                    while (Cls(_cur) == 0)
                    {
                        if (Inc(ref _cur) == -1)
                        {
                            return false;
                        }
                    }

                    if (SkipChars(Cls(_cur), forward: true))
                    {
                        return false;
                    }
                }

                Dec(ref _cur);
                stop = false;
            }

            return true;
        }

        // Vim's bck_word. An empty line stops the move.
        private bool BckWord(int count)
        {
            while (--count >= 0)
            {
                if (Dec(ref _cur) == -1)
                {
                    return false;
                }

                bool finished = false;
                while (Cls(_cur) == 0)
                {
                    if (_cur.Col == 0 && Len(_cur.Line) == 0)
                    {
                        finished = true;
                        break;
                    }

                    if (Dec(ref _cur) == -1)
                    {
                        return true;
                    }
                }

                if (!finished)
                {
                    if (SkipChars(Cls(_cur), forward: false))
                    {
                        return true;
                    }

                    Inc(ref _cur);
                }
            }

            return true;
        }

        // A sideways move that could not move leaves the column that up and down moves aim for alone, as in Vim.
        private void KeepWantUnlessMoved(Pos start)
        {
            if (_cur != start)
            {
                _wantStale = true;
            }
        }

        // Runs a motion in Normal or Visual mode. With an operator pending, the text the motion covers is the operator's.
        private void RunMotion(char key)
        {
            char op = _op;
            int count = TotalCount();
            int count1 = Math.Max(1, count);
            ClearPending();
            if (op == IgnoredOperator || (op != '\0' && ((op != 'y' && ReadOnly) || key == ' ' || key == '\r' || key == '\b')))
            {
                return;
            }

            bool visual = IsVisual;
            Pos start = _cur;
            bool linewise = false;
            bool inclusive = false;
            bool ok = true;
            switch (key)
            {
                case 'h':
                    for (int n = 0; n < count1 && _cur.Col > 0; n++)
                    {
                        _cur = new Pos(_cur.Line, _cur.Col - CharLenBefore(_cur));
                    }

                    KeepWantUnlessMoved(start);
                    break;
                case 'l':
                    for (int n = 0; n < count1; n++)
                    {
                        int len = Len(_cur.Line);
                        int step = CharLenAt(_cur);
                        bool atEnd = visual ? _cur.Col >= len : len == 0 || _cur.Col + step >= len;
                        if (atEnd)
                        {
                            // The last character of a line is part of "dl", though the caret cannot move onto the end.
                            if (op != '\0' && len > 0)
                            {
                                inclusive = true;
                            }

                            break;
                        }

                        _cur = new Pos(_cur.Line, _cur.Col + step);
                    }

                    KeepWantUnlessMoved(start);
                    break;
                case 'j':
                    linewise = true;
                    ok = CursorDown(count1, visual);
                    break;
                case 'k':
                    linewise = true;
                    ok = CursorUp(count1, visual);
                    break;
                case '$':
                    _want = int.MaxValue;
                    _wantStale = false;
                    inclusive = true;
                    ok = CursorDown(count1 - 1, visual);
                    break;
                case '0':
                    _cur = new Pos(_cur.Line, 0);
                    _wantStale = true;
                    break;
                case '^':
                    _cur = new Pos(_cur.Line, FirstNonBlank(_cur.Line, fix: true));
                    _wantStale = true;
                    break;
                case 'G':
                case 'g':
                    {
                        int line = count > 0 ? count : (key == 'G' ? _doc.LineCount : 1);
                        line = Math.Clamp(line, 1, _doc.LineCount);
                        _cur = new Pos(line, FirstNonBlank(line, fix: true));
                        linewise = true;
                        _wantStale = true;
                    }

                    break;
                case 'w':
                case 'e':
                    {
                        bool wordEnd = key == 'e';
                        bool stop = false;
                        inclusive = wordEnd;
                        if (!wordEnd && op == 'c')
                        {
                            // "cw" on a word changes to its end, as "ce" does, and on the last character of a word only
                            // that character; on blanks it changes like "dw", and on an empty line like plain "w".
                            char under = CharAt(_cur);
                            if (under != '\0' && !IsBlank(under))
                            {
                                inclusive = true;
                                wordEnd = true;
                                stop = true;
                            }
                        }

                        // Failing to move is only a beep without an operator; with one the operator still runs.
                        if (wordEnd)
                        {
                            EndWord(count1, stop);
                        }
                        else
                        {
                            FwdWord(count1, op != '\0');
                        }

                        // Outside Visual mode the caret does not stay past the last character of a line.
                        if (!visual && Lt(start, _cur) && _cur.Col > 0 && AtNul(_cur))
                        {
                            _cur = new Pos(_cur.Line, _cur.Col - CharLenBefore(_cur));
                            inclusive = true;
                        }

                        _wantStale = true;
                    }

                    break;
                case 'b':
                    ok = BckWord(count1);
                    _wantStale = true;
                    break;
                case ' ':
                    for (int n = 0; n < count1; n++)
                    {
                        int len = Len(_cur.Line);
                        int step = CharLenAt(_cur);
                        if (len > 0 && _cur.Col + step < len)
                        {
                            _cur = new Pos(_cur.Line, _cur.Col + step);
                        }
                        else if (_cur.Line < _doc.LineCount)
                        {
                            _cur = new Pos(_cur.Line + 1, 0);
                        }
                        else
                        {
                            break;
                        }
                    }

                    KeepWantUnlessMoved(start);
                    break;
                case '\b':
                    for (int n = 0; n < count1; n++)
                    {
                        if (_cur.Col > 0)
                        {
                            _cur = new Pos(_cur.Line, _cur.Col - CharLenBefore(_cur));
                        }
                        else if (_cur.Line > 1)
                        {
                            int previous = _cur.Line - 1;
                            _cur = new Pos(previous, ColAdvance(previous, int.MaxValue, oneMore: false));
                        }
                        else
                        {
                            break;
                        }
                    }

                    KeepWantUnlessMoved(start);
                    break;
                case '\r':
                    ok = CursorDown(count1, visual: false);
                    if (ok)
                    {
                        BeginLine(white: true, fix: true);
                    }

                    break;
            }

            if (op != '\0')
            {
                if (ok)
                {
                    ApplyOperator(op, start, linewise, inclusive);
                }
                else if (!visual)
                {
                    ClampNormal();
                }

                return;
            }

            if (!visual)
            {
                ClampNormal();
            }
        }
    }
}
