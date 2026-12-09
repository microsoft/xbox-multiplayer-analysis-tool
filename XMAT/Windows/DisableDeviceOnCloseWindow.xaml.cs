// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;

namespace XMAT
{
    /// <summary>
    /// Interaction logic for DisableDeviceOnCloseWindow.xaml: asks whether to disable a console's proxy as its capture
    /// closes. Its DataContext names the console (DeviceName). The original look asks Yes or No; the new look asks as a
    /// confirmation does, with buttons that say what each answer does.
    /// </summary>
    public partial class DisableDeviceOnCloseWindow : Window
    {
        public DisableDeviceOnCloseWindow()
        {
            InitializeComponent();

            DisableDeviceOnCloseControl.Title = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_TITLE");
            OkButton.Content = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_YES");
            CancelButton.Content = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_NO");
            PromptPartOne.Text = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_PROMPT1");
            PromptPartTwo.Text = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_PROMPT2");
            PromptPartThree.Text = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_PROMPT3");
            AlwaysShow.Content = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_ALWAYS");

            MessageText.Text = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_MESSAGE");
            AskAgainBox.Content = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_ALWAYS");
            DisableButton.Content = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_ACTION");
            KeepButton.Content = Localization.GetLocalizedString("PROXY_ERROR_DISABLE_KEEP");
        }

        // The new look's question, with the console's name in place of {0}.
        public static string HeadingFormat => Localization.GetLocalizedString("PROXY_ERROR_DISABLE_HEADING", "{0}");

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            this.DialogResult = true;
            this.Close();
        }
    }
}
