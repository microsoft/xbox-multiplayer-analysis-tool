// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using ICSharpCode.AvalonEdit.Editing;

namespace XMAT.Tests
{
    // AvalonEdit also copies as HTML in its highlighting colors, which XMAT takes from the theme, so the Dark theme's light
    // colors would be pasted onto white pages. A code editor copies plain text, as a text box does. This reads the data
    // object that Copy and drag would use, and asks the editor about each format as AvalonEdit's copy of a whole line
    // does, without touching the clipboard.
    internal static class PlainTextCopyAssert
    {
        internal static void OffersPlainTextOnly(TextArea area)
        {
            Assert.NotEqual(0, area.Document.TextLength);
            area.Selection = Selection.Create(area, 0, area.Document.TextLength);

            DataObject data = area.Selection.CreateDataObject(area);

            Assert.DoesNotContain(DataFormats.Html, data.GetFormats());
            Assert.Equal(area.Document.Text.ReplaceLineEndings(), data.GetText().ReplaceLineEndings());
            Assert.True(Refuses(area, DataFormats.Html));
            Assert.False(Refuses(area, DataFormats.UnicodeText));
        }

        private static bool Refuses(TextArea area, string format)
        {
            var setting = new DataObjectSettingDataEventArgs(new DataObject(), format);
            area.RaiseEvent(setting);
            return setting.CommandCancelled;
        }
    }
}
