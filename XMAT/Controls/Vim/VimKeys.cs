// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Windows;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;

namespace XMAT
{
    // Gives an AvalonEdit editor Vim-style keys. Bind IsEnabled to VimSettings.Current.IsEnabled and the editor follows the
    // preference live. ModeText and ModeName describe the editor's mode for the indicator drawn under it: ModeText is what
    // is shown, ModeName what a screen reader says.
    public static class VimKeys
    {
        public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(VimKeys), new PropertyMetadata(false, OnIsEnabledChanged));

        // The handler that gives the editor its Vim keys, for as long as IsEnabled is true.
        private static readonly DependencyProperty HandlerProperty = DependencyProperty.RegisterAttached(
            "Handler", typeof(VimInputHandler), typeof(VimKeys), new PropertyMetadata(null));

        private static readonly DependencyPropertyKey ModeTextPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
            "ModeText", typeof(string), typeof(VimKeys), new PropertyMetadata(string.Empty));

        private static readonly DependencyPropertyKey ModeNamePropertyKey = DependencyProperty.RegisterAttachedReadOnly(
            "ModeName", typeof(string), typeof(VimKeys), new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty ModeTextProperty = ModeTextPropertyKey.DependencyProperty;

        public static readonly DependencyProperty ModeNameProperty = ModeNamePropertyKey.DependencyProperty;

        // The keyboard modifiers the handler sees. Tests replace it, because Keyboard.Modifiers reads the real keyboard.
        internal static Func<ModifierKeys> Modifiers { get; set; } = static () => Keyboard.Modifiers;

        public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

        public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

        // For example "-- INSERT --"; empty while the editor has no Vim keys.
        public static string GetModeText(DependencyObject element) => (string)element.GetValue(ModeTextProperty);

        // For example "Vim insert mode".
        public static string GetModeName(DependencyObject element) => (string)element.GetValue(ModeNameProperty);

        // The name goes first, so a screen reader that reads the text when it changes already has the name to read.
        internal static void SetMode(DependencyObject element, string name, string text)
        {
            element.SetValue(ModeNamePropertyKey, name);
            element.SetValue(ModeTextPropertyKey, text);
        }

        internal static void ClearMode(DependencyObject element)
        {
            element.ClearValue(ModeNamePropertyKey);
            element.ClearValue(ModeTextPropertyKey);
        }

        private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            if (element is not TextEditor editor)
            {
                return;
            }

            var handler = (VimInputHandler)element.GetValue(HandlerProperty);
            if ((bool)e.NewValue)
            {
                if (handler == null)
                {
                    element.SetValue(HandlerProperty, new VimInputHandler(editor));
                }
            }
            else if (handler != null)
            {
                handler.Dispose();
                element.ClearValue(HandlerProperty);
            }
        }
    }
}
