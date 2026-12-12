// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace XMAT
{
    // Behavior shared with the original look's toolbar overflow menu.
    public static class ToolbarOverflow
    {
        // WPF does not restore focus when Escape originates inside a nested overflow control.
        public static readonly DependencyProperty ReturnsOnEscapeProperty = DependencyProperty.RegisterAttached(
            "ReturnsOnEscape", typeof(bool), typeof(ToolbarOverflow), new PropertyMetadata(false, ReturnsOnEscapeChanged));

        public static string MoreText => Localization.GetLocalizedString("TOOLBAR_MORE_ACTIONS");

        public static bool GetReturnsOnEscape(DependencyObject element) => (bool)element.GetValue(ReturnsOnEscapeProperty);

        public static void SetReturnsOnEscape(DependencyObject element, bool value) =>
            element.SetValue(ReturnsOnEscapeProperty, value);

        private static void ReturnsOnEscapeChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            if (element is not UIElement panel)
            {
                return;
            }
            panel.KeyDown -= Panel_KeyDown;
            if ((bool)e.NewValue)
            {
                panel.KeyDown += Panel_KeyDown;
            }
        }

        // The button takes the focus before the menu closes, as a menu that closes with the focus in it drops the focus.
        private static void Panel_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled || e.Key != Key.Escape || sender is not FrameworkElement { TemplatedParent: ToolBar toolBar })
            {
                return;
            }
            if (toolBar.Template.FindName("OverflowButton", toolBar) is UIElement button)
            {
                button.Focus();
            }
            toolBar.SetCurrentValue(ToolBar.IsOverflowOpenProperty, false);
            e.Handled = true;
        }
    }
}
