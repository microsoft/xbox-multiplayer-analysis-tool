// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT
{
    // The labels of the text menu (Styles/Inputs.xaml, TextContextMenu), which text boxes and the code editor open in
    // the new look in place of WPF's own menu.
    public static class TextMenu
    {
        public static string CutText => Localization.GetLocalizedString("MENU_CUT");

        public static string CopyText => Localization.GetLocalizedString("MENU_COPY");

        public static string PasteText => Localization.GetLocalizedString("MENU_PASTE");

        public static string SelectAllText => Localization.GetLocalizedString("MENU_SELECT_ALL");
    }
}
