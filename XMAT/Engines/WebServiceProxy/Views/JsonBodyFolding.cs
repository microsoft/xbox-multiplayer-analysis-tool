// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Windows.Input;
using System.Windows.Media.TextFormatting;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;

namespace XMAT.WebServiceCapture
{
    internal static class JsonBodyFolding
    {
        // Only the already formatted, bounded preview is scanned. A truncated preview can still contain complete
        // inner containers; leave unmatched containers and delimiters inside strings alone.
        internal static IEnumerable<NewFolding> Create(string text)
        {
            var folds = new List<NewFolding>();
            var openings = new Stack<(char Delimiter, int Offset, int Line)>();
            int line = 0;
            bool inString = false;
            for (int offset = 0; offset < text.Length; offset++)
            {
                char character = text[offset];
                if (inString)
                {
                    if (character == '\\')
                        offset++;
                    else if (character == '"')
                        inString = false;
                    continue;
                }

                switch (character)
                {
                    case '"':
                        inString = true;
                        break;
                    case '\n':
                        line++;
                        break;
                    case '{':
                    case '[':
                        openings.Push((character, offset, line));
                        break;
                    case '}':
                    case ']':
                        if (!openings.TryPop(out var opening) ||
                            opening.Delimiter != (character == '}' ? '{' : '['))
                            return System.Array.Empty<NewFolding>();
                        if (opening.Line < line)
                            folds.Add(new NewFolding(opening.Offset + 1, offset) { Name = "..." });
                        break;
                }
            }
            folds.Sort((left, right) => left.StartOffset.CompareTo(right.StartOffset));
            return folds;
        }

        // The built-in folding renderer uses a process-wide gray brush. These properly nested JSON folds use
        // normal text formatting instead, so even two differently themed views keep their own readable markers.
        internal sealed class MarkerGenerator(FoldingManager manager) : VisualLineElementGenerator
        {
            public override int GetFirstInterestedOffset(int startOffset) => manager.GetNextFoldedFoldingStart(startOffset);

            public override VisualLineElement ConstructElement(int offset)
            {
                FoldingSection section = manager.GetNextFolding(offset);
                return section is { IsFolded: true } && section.StartOffset == offset ? new Marker(section) : null;
            }

            private sealed class Marker(FoldingSection section) : FormattedTextElement("...", section.Length)
            {
                public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
                {
                    TextRunProperties.SetForegroundBrush(context.GlobalTextRunProperties.ForegroundBrush);
                    return base.CreateTextRun(startVisualColumn, context);
                }

                protected override void OnMouseDown(MouseButtonEventArgs e)
                {
                    if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
                    {
                        section.IsFolded = false;
                        e.Handled = true;
                    }
                    else
                    {
                        base.OnMouseDown(e);
                    }
                }
            }
        }
    }
}
