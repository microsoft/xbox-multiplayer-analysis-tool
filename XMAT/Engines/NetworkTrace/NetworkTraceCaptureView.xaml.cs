// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using XMAT;
using XMAT.Models;
using XMAT.NetworkTrace;
using XMAT.NetworkTrace.Models;
using XMAT.SharedInterfaces;

namespace NetworkTraceCaptureControls
{
    /// <summary>
    /// Interaction logic for CaptureConnectionView.xaml
    /// </summary>
    public partial class NetworkTraceCaptureView : UserControl
    {
        // The new look's Packet Data: wide enough for a row of 16 bytes in hex.
        private const double PacketDataWidth = 384;

        private readonly CaptureAppModel _appModel;
        private readonly Action<Exception> _reportError;

        // Potential TODO: Move this to the CaptureController to save state between tabs?
        public NetworkTraceCaptureView()
            : this(CaptureAppModel.AppModel)
        {
        }

        internal NetworkTraceCaptureView(CaptureAppModel appModel, Action<Exception> reportError = null)
        {
            _appModel = appModel ?? throw new ArgumentNullException(nameof(appModel));
            _reportError = reportError;
            InitializeComponent();

            AnalyzeCaptureButton.Content = XMAT.Localization.GetLocalizedString("NETCAP_ANALYZE");
            AnalyzeCaptureButton.ToolTip = XMAT.Localization.GetLocalizedString("ANALYZE_CAPTURE_REQUIRES_STOP_TOOLTIP");
            ClearCapturesButton.Content = XMAT.Localization.GetLocalizedString("NETCAP_CLEAR");
            AcknowledgeRecoveryButton.Content = XMAT.Localization.GetLocalizedString("NETCAP_ACK_RECOVERY");
            PacketRawTextTab.Header = XMAT.Localization.GetLocalizedString("NETCAP_PACKET_DATA");
            FiltersText.Text = XMAT.Localization.GetLocalizedString("GENERIC_FILTERS");

            PidFilters.FilterDesc = XMAT.Localization.GetLocalizedString("NETCAP_FILTER_PROCESID");
            TidFilters.FilterDesc = XMAT.Localization.GetLocalizedString("NETCAP_FILTER_THREADID");
            ProtocolFilters.FilterDesc = XMAT.Localization.GetLocalizedString("NETCAP_FILTER_PROTOCOL");
            SourceIpFilters.FilterDesc = XMAT.Localization.GetLocalizedString("NETCAP_FILTER_SOURCEIP");
            DestIpFilters.FilterDesc = XMAT.Localization.GetLocalizedString("NETCAP_FILTER_DESTIP");
            ShowLookWidths();
            PropertyChangedEventManager.AddHandler(LookState.Current, LookState_Changed, nameof(LookState.IsNewLook));

            PacketList.Columns[0].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_TIMESTAMP");
            PacketList.Columns[1].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_PROTOCOL");
            PacketList.Columns[2].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_STARTPACKET");
            PacketList.Columns[3].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_ENDPACKET");
            PacketList.Columns[4].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_FRAGMENT");
            PacketList.Columns[5].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_SEND");
            PacketList.Columns[6].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_RECEIVE");
            PacketList.Columns[7].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_LENGTH");
            PacketList.Columns[8].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_SOURCEIP");
            PacketList.Columns[9].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_DESTIP");
            PacketList.Columns[10].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_SOURCEMAC");
            PacketList.Columns[11].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_DESTMAP");
            PacketList.Columns[12].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_TYPE");
            PacketList.Columns[13].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_PROCESSID");
            PacketList.Columns[14].Header = XMAT.Localization.GetLocalizedString("NETCAP_HEADER_THREADID");

            // Screen readers and tooltips give the abbreviated column headers their full names, which also title the
            // columns' summaries.
            string[] fullNames =
            {
                null, "A11Y_COLUMN_PROTOCOL", "A11Y_COLUMN_START_OF_PACKET", "A11Y_COLUMN_END_OF_PACKET",
                "A11Y_COLUMN_FRAGMENT", "A11Y_COLUMN_SENT", "A11Y_COLUMN_RECEIVED", "A11Y_COLUMN_LENGTH",
                "A11Y_COLUMN_SOURCE_IP", "A11Y_COLUMN_DESTINATION_IP", "A11Y_COLUMN_SOURCE_MAC",
                "A11Y_COLUMN_DESTINATION_MAC", null, "A11Y_COLUMN_PROCESS_ID", "A11Y_COLUMN_THREAD_ID",
            };
            for (int column = 0; column < fullNames.Length; column++)
            {
                if (fullNames[column] != null)
                {
                    DataGridColumnInfo.SetDescription(PacketList.Columns[column], XMAT.Localization.GetLocalizedString(fullNames[column]));
                }
            }

            AutomationProperties.SetName(PacketList, XMAT.Localization.GetLocalizedString("A11Y_PACKETS_TABLE"));
            AutomationProperties.SetName(PacketSplitter, XMAT.Localization.GetLocalizedString("A11Y_SPLITTER_PACKETS"));
            ColumnSummary.SetSource(PacketList, this);
        }

        public static string EnabledText
        {
            get { return XMAT.Localization.GetLocalizedString("NETCAP_START"); }
        }

        public static string DisabledText
        {
            get { return XMAT.Localization.GetLocalizedString("NETCAP_STOP"); }
        }

        private async void StartStopCapture_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (DataContext is not ICaptureDeviceContext captureDeviceContext ||
                captureDeviceContext.CaptureController is not NetworkTraceCaptureController ntdcc ||
                !CanStartStopCapture(captureDeviceContext, ntdcc))
            {
                return;
            }

            try
            {
                var result = await _appModel.CaptureOperations.SetRunningAsync(
                    captureDeviceContext, !ntdcc.IsCapturing);
                if (result.Failure == CaptureOperationFailure.ElevationRequired)
                {
                    OfferElevation();
                }
                else if (!result.Succeeded)
                {
                    MessageWindow.Show(XMAT.Localization.GetLocalizedString("NETCAP_OPERATION_UNAVAILABLE", result.Failure),
                        XMAT.Localization.GetLocalizedString("NETCAP_ERROR"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (UnauthorizedAccessException)
            {
                OfferElevation();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                if (_reportError != null)
                {
                    _reportError(ex);
                }
                else
                {
                    MessageWindow.Show(ntdcc.RecoveryRequired ? ntdcc.RecoveryStatusText : ex.Message,
                        XMAT.Localization.GetLocalizedString("NETCAP_ERROR"));
                }
            }
        }

        private static void OfferElevation()
        {
            if (MessageWindow.Show(XMAT.Localization.GetLocalizedString("ELEVATION_REQUIRED_MESSAGE"),
                XMAT.Localization.GetLocalizedString("ELEVATION_REQUIRED_TITLE"), MessageBoxButton.YesNo,
                MessageBoxImage.Exclamation, MessageBoxResult.No) == MessageBoxResult.Yes)
                PublicUtilities.RestartAsAdmin();
        }

        private void AcknowledgeRecovery_CanExecute(object sender, CanExecuteRoutedEventArgs e) =>
            e.CanExecute = DataContext is ICaptureDeviceContext
            {
                IsReadOnly: false,
                CaptureController: NetworkTraceCaptureController { RecoveryRequired: true, IsTransitioning: false }
            } &&
                _appModel.CanModifyCaptureData;

        private async void AcknowledgeRecovery_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (DataContext is not ICaptureDeviceContext target ||
                target.CaptureController is not NetworkTraceCaptureController controller ||
                MessageWindow.Show(XMAT.Localization.GetLocalizedString("NETCAP_ACK_RECOVERY_CONFIRM",
                    target.DeviceName, controller.LocalTraceSession ?? "-"),
                    XMAT.Localization.GetLocalizedString("NETCAP_ERROR"), MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            try
            { await _appModel.CaptureRecoveryOperations.AcknowledgeExternalTraceRecoveryAsync(target); }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                MessageWindow.Show(XMAT.Localization.GetLocalizedString("NETCAP_RECOVERY_ACK_FAILED"),
                    XMAT.Localization.GetLocalizedString("NETCAP_ERROR"));
            }
        }

        private void StartStopCapture_CanExecute(object sender, CanExecuteRoutedEventArgs e) =>
            e.CanExecute = DataContext is ICaptureDeviceContext target &&
                target.CaptureController is NetworkTraceCaptureController controller &&
                CanStartStopCapture(target, controller);

        private bool CanStartStopCapture(ICaptureDeviceContext target, NetworkTraceCaptureController controller) =>
            !target.IsReadOnly && !controller.IsTransitioning &&
            (controller.IsCapturing
                ? _appModel.CanStopCaptures &&
                    controller.DeviceStatus is DeviceStatusEnum.Tracing or DeviceStatusEnum.RecoveryRequired
                : _appModel.CanModifyCaptureData && controller.DeviceStatus == DeviceStatusEnum.Idle);

        public ObservableCollection<NetworkTracePacketDataModel> NetworkTracePackets { get; set; }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            var ntdcc = (this.DataContext as ICaptureDeviceContext).CaptureController as NetworkTraceCaptureController;

            (PacketList.Items as INotifyCollectionChanged).CollectionChanged += NetworkTraceCaptureView_CollectionChanged;
            ntdcc.PropertyChanged += Ntdcc_PropertyChanged;

            if (ntdcc.NetworkTracePackets.Count > 0)
            {
                BuildFilters();
                UpdateFilteredData();
            }
        }

        private void Ntdcc_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(NetworkTraceCaptureController.DeviceStatus)
                or nameof(NetworkTraceCaptureController.IsTransitioning))
            {
                CommandManager.InvalidateRequerySuggested();
            }
            else if (e.PropertyName == nameof(NetworkTraceCaptureController.NetworkTracePackets))
            {
                UpdateFilteredData();
            }
            else if (e.PropertyName == nameof(NetworkTraceCaptureController.IsCapturing))
            {
                var ntdcc = (this.DataContext as ICaptureDeviceContext).CaptureController as NetworkTraceCaptureController;

                if (ntdcc.IsCapturing == false)
                {
                    BuildFilters();
                    UpdateFilteredData();
                }
            }
        }

        private void NetworkTraceCaptureView_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            var captureDeviceContext = this.DataContext as ICaptureDeviceContext;
            if (captureDeviceContext != null)
            {
                var ntdcc = captureDeviceContext.CaptureController as NetworkTraceCaptureController;

                if (ntdcc != null)
                {
                    ntdcc.FilteredItems = PacketList.Items;
                }
            }
        }

        private void OnFiltersChanged(object sender, RoutedEventArgs e)
        {
            if (_clearingFilters)
            {
                return;
            }

            UpdateFilteredData();
            UpdateClearFilters();
        }

        private bool _clearingFilters;

        private CheckBoxFilters[] AllFilters() => new[] { PidFilters, TidFilters, ProtocolFilters, SourceIpFilters, DestIpFilters };

        // The new look's Clear filters is available while any filter is on.
        private void UpdateClearFilters() =>
            ClearFiltersButton.IsEnabled = LookState.Current.IsNewLook && AllFilters().Any(filter => filter.IsFilterEnabled);

        private void LookState_Changed(object sender, PropertyChangedEventArgs e)
        {
            ShowLookWidths();
            UpdateClearFilters();
        }

        // The look's widths for the packets and Packet Data. A drag of the splitter gives one of them a width of its own,
        // which the other look doesn't expect: the new look's star column is the packets', the original look's Packet
        // Data's. So both take the look's widths again when the look changes, and one of them always takes the rest.
        private void ShowLookWidths()
        {
            bool newLook = LookState.Current.IsNewLook;
            PacketsColumn.Width = newLook ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            PacketDataColumn.Width = newLook ? new GridLength(PacketDataWidth) : new GridLength(1, GridUnitType.Star);
        }

        private void ClearFilters_Click(object sender, RoutedEventArgs e) => ClearFilters();

        // Turns every filter off and filters the packets once.
        internal void ClearFilters()
        {
            _clearingFilters = true;
            try
            {
                foreach (CheckBoxFilters filter in AllFilters())
                {
                    filter.ShowAll();
                }
            }
            finally
            {
                _clearingFilters = false;
            }

            UpdateFilteredData();
            UpdateClearFilters();
        }

        // Whether TEXT is checked in LIST; a value that isn't in it yet starts as FILTER says (NewValuesChecked).
        private static bool ItemIsChecked(IEnumerable list, string text, CheckBoxFilters filter)
        {
            foreach (CheckedListItem item in list)
            {
                if (item.Text == text)
                {
                    return item.IsChecked;
                }
            }

            return filter.NewValuesChecked;
        }

        private void UpdateFilterList(IEnumerable items, ObservableCollection<CheckedListItem> list)
        {
            list.Clear();

            foreach (CheckedListItem item in items)
            {
                list.Add(item);
            }
        }

        private void BuildFilters()
        {
            var captureDeviceContext = this.DataContext as ICaptureDeviceContext;
            if (captureDeviceContext != null)
            {
                var ntdcc = captureDeviceContext.CaptureController as NetworkTraceCaptureController;

                if (ntdcc != null && ntdcc.IsCapturing == false)
                {
                    var currentItems = ntdcc.PidFilterList.ToList();
                    var filterQuery =
                        from packet in ntdcc.NetworkTracePackets
                        orderby packet.ProcessId
                        group packet by packet.ProcessId into processGroup
                        select new CheckedListItem
                        {
                            Text = processGroup.Key.ToString(),
                            IsChecked = ItemIsChecked(currentItems, processGroup.Key.ToString(), PidFilters)
                        };

                    UpdateFilterList(filterQuery, ntdcc.PidFilterList);

                    currentItems = ntdcc.TidFilterList.ToList();
                    filterQuery =
                        from packet in ntdcc.NetworkTracePackets
                        orderby packet.ThreadId
                        group packet by packet.ThreadId into threadGroup
                        select new CheckedListItem
                        {
                            Text = threadGroup.Key.ToString(),
                            IsChecked = ItemIsChecked(currentItems, threadGroup.Key.ToString(), TidFilters)
                        };

                    UpdateFilterList(filterQuery, ntdcc.TidFilterList);

                    currentItems = ntdcc.ProtocolFilterList.ToList();
                    filterQuery =
                        from packet in ntdcc.NetworkTracePackets
                        orderby packet.Protocol
                        group packet by packet.Protocol into protoGroup
                        select new CheckedListItem
                        {
                            Text = GetProtocolFilterName(protoGroup.Key),
                            IsChecked = ItemIsChecked(currentItems, GetProtocolFilterName(protoGroup.Key), ProtocolFilters)
                        };

                    UpdateFilterList(filterQuery, ntdcc.ProtocolFilterList);

                    currentItems = ntdcc.SourceIpFilterList.ToList();
                    filterQuery =
                        from packet in ntdcc.NetworkTracePackets
                        orderby packet.SourceIpv4Address
                        group packet by packet.SourceIpv4Address into sourceGroup
                        select new CheckedListItem
                        {
                            Text = sourceGroup.Key,
                            IsChecked = ItemIsChecked(currentItems, sourceGroup.Key, SourceIpFilters)
                        };

                    UpdateFilterList(filterQuery, ntdcc.SourceIpFilterList);

                    currentItems = ntdcc.DestIpFilterList.ToList();
                    filterQuery =
                        from packet in ntdcc.NetworkTracePackets
                        orderby packet.DestinationIpv4Address
                        group packet by packet.DestinationIpv4Address into destGroup
                        select new CheckedListItem
                        {
                            Text = destGroup.Key,
                            IsChecked = ItemIsChecked(currentItems, destGroup.Key, DestIpFilters)
                        };

                    UpdateFilterList(filterQuery, ntdcc.DestIpFilterList);
                }
            }
        }

        private string GetProtocolFilterName(int protocolNum)
        {
            if (Enum.IsDefined(typeof(NetworkProtocol), protocolNum))
            {
                return $"{protocolNum} ({((NetworkProtocol)protocolNum).ToString()})";
            }

            return protocolNum.ToString();
        }

        private List<string> GetFilterNames(IEnumerable items)
        {
            List<string> list = new List<string>();

            foreach (CheckedListItem item in items)
            {
                if (item.IsChecked)
                {
                    list.Add(item.Text);
                }
            }

            return list;
        }

        private void UpdateFilteredData()
        {
            var captureDeviceContext = this.DataContext as ICaptureDeviceContext;
            if (captureDeviceContext != null)
            {
                var ntdcc = captureDeviceContext.CaptureController as NetworkTraceCaptureController;

                if (ntdcc != null && ntdcc.IsCapturing == false)
                {
                    var filteredList = ntdcc.NetworkTracePackets as IEnumerable<NetworkTracePacketDataModel>;

                    if (PidFilters.IsFilterEnabled)
                    {
                        var filterNames = GetFilterNames(ntdcc.PidFilterList);

                        filteredList =
                            from packet in filteredList
                            where filterNames.Contains(packet.ProcessId.ToString())
                            select packet;
                    }

                    if (TidFilters.IsFilterEnabled)
                    {
                        var filterNames = GetFilterNames(ntdcc.TidFilterList);

                        filteredList =
                            from packet in filteredList
                            where filterNames.Contains(packet.ThreadId.ToString())
                            select packet;
                    }

                    if (ProtocolFilters.IsFilterEnabled)
                    {
                        var filterNames = GetFilterNames(ntdcc.ProtocolFilterList);

                        filteredList =
                            from packet in filteredList
                            where filterNames.Contains(GetProtocolFilterName(packet.Protocol))
                            select packet;
                    }

                    if (SourceIpFilters.IsFilterEnabled)
                    {
                        var filterNames = GetFilterNames(ntdcc.SourceIpFilterList);

                        filteredList =
                            from packet in filteredList
                            where filterNames.Contains(packet.SourceIpv4Address)
                            select packet;
                    }

                    if (DestIpFilters.IsFilterEnabled)
                    {
                        var filterNames = GetFilterNames(ntdcc.DestIpFilterList);

                        filteredList =
                            from packet in filteredList
                            where filterNames.Contains(packet.DestinationIpv4Address)
                            select packet;
                    }

                    NetworkTracePackets = new ObservableCollection<NetworkTracePacketDataModel>(filteredList);
                    PacketList.ItemsSource = NetworkTracePackets;
                }
            }
        }
    }
}
