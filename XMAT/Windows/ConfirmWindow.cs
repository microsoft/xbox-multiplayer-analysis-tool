// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;

namespace XMAT
{
    // The new look's confirmation window: a ConfirmPanel, sized to it and centered on its owner. ShowDialog returns true
    // only when the action's button was chosen; Cancel, Esc, Enter and closing the window all answer no. Focus starts on
    // Cancel.
    internal sealed class ConfirmWindow : Window
    {
        internal ConfirmWindow(ConfirmPanel panel, string title)
        {
            Panel = panel;
            Title = title;
            Content = panel;
            UseDialogSettings(this);
            panel.Answered += (_, confirmed) => DialogResult = confirmed;
            Loaded += (_, _) => panel.CancelButton.Focus();
        }

        internal ConfirmPanel Panel { get; }

        // A window of the new look's dialogs, ConfirmWindow's and MessageWindow's: sized to its panel, without resizing or
        // a taskbar button, centered on its owner, on the panel surface in the window's type size.
        internal static void UseDialogSettings(Window window)
        {
            window.SizeToContent = SizeToContent.WidthAndHeight;
            window.ResizeMode = ResizeMode.NoResize;
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.UseLayoutRounding = true;
            window.SetResourceReference(BackgroundProperty, "SurfacePanelBrush");
            window.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            window.SetResourceReference(FontSizeProperty, "BaseFontSize");
        }
    }
}
