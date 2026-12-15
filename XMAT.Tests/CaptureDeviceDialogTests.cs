// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net.NetworkInformation;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests
{
    // The dialogs about a capture's device: Add Device, the original look's New Capture, the prompt to disable a
    // console's proxy as its capture closes, and Source Address.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class CaptureDeviceDialogTests(CaptureUiApplicationFixture application)
    {
        // The original look's New Capture opens on the local PC and Web Proxy, as the new look's does: only one device is
        // chosen, so Add capture adds the PC.
        [Fact]
        public void AddDialog_OpensOnTheLocalPcAndWebProxy()
        {
            application.Run(_ =>
            {
                var selector = new AddDeviceWindow();
                try
                {
                    string[] devices = { "LocalPC", "DefaultConsole", "CustomIpHostnameConsole", "GenericDevice", "WindowsHandheldOrRemoteDevice" };
                    Assert.Equal(
                        new[] { "LocalPC" },
                        devices.Where(name => ((RadioButton)selector.FindName(name)).IsChecked == true));
                    Assert.True(((RadioButton)selector.FindName("WebProxyLabel")).IsChecked);
                }
                finally
                {
                    selector.Close();
                }
            });
        }

        // In the new look the prompt to disable a console's proxy as its capture closes asks as a confirmation does: a
        // heading that names the console, what each answer does, the option to be asked again, and buttons that say what
        // they do. Disable proxy answers yes and is the default, Keep proxy answers no, as Yes and No do in the original
        // look, which keeps its own layout.
        [Fact]
        public void ClosePrompt_AsksAsAConfirmationInTheNewLook()
        {
            application.Run(_ =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    foreach (bool disable in new[] { true, false })
                    {
                        var preferences = new PreferencesModel { PromptToDisableOnClose = true };
                        var prompt = new DisableDeviceOnCloseWindow
                        {
                            WindowStartupLocation = WindowStartupLocation.Manual,
                            Left = -12000,
                            Top = -12000,
                            DataContext = new ClosePromptContext("Kit-1", new ClosePromptMethod(preferences)),
                        };
                        Exception failure = null;
                        prompt.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                        {
                            try
                            {
                                Assert.Equal(Visibility.Collapsed, prompt.OriginalLayout.Visibility);
                                Assert.Equal(
                                    Localization.GetLocalizedString("PROXY_ERROR_DISABLE_HEADING", "Kit-1"), prompt.HeadingText.Text);
                                Assert.Equal(Localization.GetLocalizedString("PROXY_ERROR_DISABLE_MESSAGE"), prompt.MessageText.Text);
                                Assert.Equal(Localization.GetLocalizedString("PROXY_ERROR_DISABLE_ACTION"), prompt.DisableButton.Content);
                                Assert.Equal(Localization.GetLocalizedString("PROXY_ERROR_DISABLE_KEEP"), prompt.KeepButton.Content);
                                Assert.True(prompt.DisableButton.IsDefault && prompt.KeepButton.IsCancel);
                                Assert.True(prompt.AskAgainBox.IsChecked);
                                prompt.AskAgainBox.IsChecked = false;
                                Assert.False(preferences.PromptToDisableOnClose);
                                Button answer = disable ? prompt.DisableButton : prompt.KeepButton;
                                ((IInvokeProvider)new ButtonAutomationPeer(answer).GetPattern(PatternInterface.Invoke)).Invoke();
                            }
                            catch (Exception exception)
                            {
                                failure = exception;
                            }
                            finally
                            {
                                // Only if the answer didn't close it, so a failure can't hang the run.
                                prompt.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                                {
                                    if (prompt.IsVisible)
                                    {
                                        prompt.Close();
                                    }
                                }));
                            }
                        }));
                        bool? answered = prompt.ShowDialog();
                        if (failure != null)
                        {
                            ExceptionDispatchInfo.Capture(failure).Throw();
                        }

                        Assert.Equal<bool?>(disable, answered);
                    }

                    var original = new DisableDeviceOnCloseWindow();
                    LookState.Current.IsNewLook = false;
                    Assert.Equal(Visibility.Visible, original.OriginalLayout.Visibility);
                    Assert.Equal(Visibility.Collapsed, original.NewLookLayout.Visibility);
                    original.Close();
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // A ping from one of the PC's addresses reads as words beside its address: that the console answered, and how
        // fast, or why it didn't.
        [Theory]
        [InlineData(IPStatus.Success, 3, "Reachable, 3 ms")]
        [InlineData(IPStatus.Success, 0, "Reachable, under 1 ms")]
        [InlineData(IPStatus.TimedOut, 0, "Timed out")]
        [InlineData(IPStatus.DestinationHostUnreachable, 0, "Host unreachable")]
        [InlineData(IPStatus.DestinationNetworkUnreachable, 0, "Network unreachable")]
        [InlineData(IPStatus.TtlExpired, 0, "Unreachable")]
        [InlineData(IPStatus.Unknown, 0, "Ping failed")]
        public void SourceAddressDialog_ShowsAPingsResultInWords(IPStatus status, int milliseconds, string shown) =>
            Assert.Equal(shown, SourceAddressWindow.PingResultText(status, TimeSpan.FromMilliseconds(milliseconds)));

        private sealed record ClosePromptContext(string DeviceName, ClosePromptMethod CaptureMethod);

        private sealed record ClosePromptMethod(PreferencesModel PreferencesModel);
    }
}