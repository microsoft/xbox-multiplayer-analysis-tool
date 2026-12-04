// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    /// <summary>
    /// Interaction logic for SourceAddressWindow.xaml: asks which of the PC's addresses the proxy uses to reach a
    /// console, with Ping Device beside each to try it first.
    /// </summary>
    public partial class SourceAddressWindow : Window
    {
        public SourceAddressWindow()
        {
            InitializeComponent();
            Title = Localization.GetLocalizedString("PROXY_SOURCE_TITLE");
            SelectLabel.Content = Localization.GetLocalizedString("PROXY_SOURCE_LABEL");
            OkButton.Content = Localization.GetLocalizedString("PROXY_SOURCE_SELECT");
            CancelButton.Content = Localization.GetLocalizedString("PROXY_SOURCE_CANCEL");
        }

        // The label of each address's Ping Device button.
        public static string PingButtonText => Localization.GetLocalizedString("PROXY_SOURCE_PING");

        // How a ping from an address went, in words: that the console answered, and how fast, or why it didn't.
        internal static string PingResultText(IPStatus status, TimeSpan roundTripTime) => status switch
        {
            IPStatus.Success => roundTripTime < TimeSpan.FromMilliseconds(1)
                ? Localization.GetLocalizedString("PROXY_SOURCE_REACHABLE_FAST")
                : Localization.GetLocalizedString("PROXY_SOURCE_REACHABLE", (long)roundTripTime.TotalMilliseconds),
            IPStatus.TimedOut or IPStatus.TtlReassemblyTimeExceeded =>
                Localization.GetLocalizedString("PROXY_SOURCE_TIMED_OUT"),
            IPStatus.DestinationHostUnreachable => Localization.GetLocalizedString("PROXY_SOURCE_HOST_UNREACHABLE"),
            IPStatus.DestinationNetworkUnreachable =>
                Localization.GetLocalizedString("PROXY_SOURCE_NETWORK_UNREACHABLE"),
            IPStatus.DestinationUnreachable or IPStatus.DestinationProtocolUnreachable
                or IPStatus.DestinationPortUnreachable or IPStatus.DestinationScopeMismatch or IPStatus.BadDestination
                or IPStatus.BadRoute or IPStatus.TtlExpired or IPStatus.TimeExceeded =>
                Localization.GetLocalizedString("PROXY_SOURCE_UNREACHABLE"),
            _ => Localization.GetLocalizedString("PROXY_SOURCE_PING_FAILED"),
        };

        internal PingableSourceAddressModel SelectedSourceAddress
        {
            get
            {
                foreach (PingableSourceAddressModel model in this.SourceAddressList.ItemsSource)
                {
                    if (model.IsSelected)
                    {
                        return model;
                    }
                }
                return null;
            }
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void PingDevice_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            PingableSourceAddressModel pingParameters = e.Parameter as PingableSourceAddressModel;
            e.CanExecute = pingParameters.CanPing;
        }

        private async void PingDevice_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            PingableSourceAddressModel pingParameters = e.Parameter as PingableSourceAddressModel;
            pingParameters.CanPing = false;
            pingParameters.PingStatus = Localization.GetLocalizedString("PROXY_SOURCE_PINGING");
            using (var bo = PublicUtilities.BlockingOperation())
            {
                await Task.Run(() =>
                {
                    string pingResult = string.Empty;
                    try
                    {
                        IntPtr? icmpHandle = InteropPublicUtilities.IcmpInterop.GetIcmpHandle();
                        InteropPublicUtilities.PingReply reply = InteropPublicUtilities.Send(
                            icmpHandle.Value,
                            pingParameters.SourceAddress,
                            pingParameters.DestinationAddress);
                        InteropPublicUtilities.IcmpInterop.ReleaseIcmpHandle(icmpHandle);
                        pingResult = PingResultText(reply.Status, reply.RoundTripTime);
                    }
                    catch (Exception)
                    {
                        pingResult = Localization.GetLocalizedString("PROXY_SOURCE_PING_FAILED");
                    }
                    finally
                    {
                        PublicUtilities.SafeInvoke(() =>
                        {
                            pingParameters.PingStatus = pingResult;
                            pingParameters.CanPing = true;
                        });
                    }
                });
            }
        }
    }
}
