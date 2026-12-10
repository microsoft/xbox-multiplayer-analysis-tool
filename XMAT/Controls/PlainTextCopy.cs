// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using ICSharpCode.AvalonEdit.Editing;

namespace XMAT
{
    // A code editor copies, and drags, plain text, as a text box does. AvalonEdit would also copy the text as HTML in its
    // highlighting colors, which XMAT takes from the theme, so the Dark theme's light colors would be pasted onto white
    // pages, such as an email.
    internal static class PlainTextCopy
    {
        internal static void Install(TextArea area) => DataObject.AddSettingDataHandler(area, RefuseHtml);

        private static void RefuseHtml(object sender, DataObjectSettingDataEventArgs e)
        {
            if (e.Format == DataFormats.Html)
            {
                e.CancelCommand();
            }
        }
    }
}
