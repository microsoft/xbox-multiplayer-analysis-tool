// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Text.Json;
using XMAT.NetworkTrace;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Models
{
    internal class CaptureDeviceContextModel : ICaptureDeviceContext, INotifyPropertyChanged
    {
        private DeviceType _deviceType;
        private CaptureType _captureType;
        private string _deviceName;
        private bool _isEnabled;
        private bool _isReadOnly;
        private Color _deviceColor;
        private IDeviceCaptureController _captureController;

        public DeviceType DeviceType { get => _deviceType; internal set { _deviceType = value; RaisePropertyChange(); } }

        public CaptureType CaptureType { get => _captureType; internal set { _captureType = value; RaisePropertyChange(); } }

        public string DeviceName { get => _deviceName; internal set { _deviceName = value; RaisePropertyChange(); } }

        public bool IsSelected { get => _isEnabled; set { _isEnabled = value; RaisePropertyChange(); } }

        public bool IsReadOnly { get => _isReadOnly; set { _isReadOnly = value; RaisePropertyChange(); } }

        public Color DeviceColor { get => _deviceColor; set { _deviceColor = value; RaisePropertyChange(); } }

        public IDeviceCaptureController CaptureController { get => _captureController; internal set { _captureController = value; RaisePropertyChange(); } }

        public string CaptureTypeString
        {
            get
            {
                switch (CaptureType)
                {
                    case CaptureType.WebProxy:
                        return Localization.GetLocalizedString("WEBCAP_CAPTURE_TYPE_PROXY");
                    case CaptureType.NetworkTrace:
                        return Localization.GetLocalizedString("WEBCAP_CAPTURE_TYPE_TRACE");
                    default:
                        return Localization.GetLocalizedString("WEBCAP_CAPTURE_TYPE_UNKNOWN");
                }
            }

        }
        internal CaptureDeviceContextModel(
            DeviceType deviceType,
            string deviceName,
            CaptureType captureType,
            bool readOnly,
            object serializedParameters,
            bool deferPortAllocation = false,
            HostListPolicy hostListPolicy = null,
            Func<IWebServiceProxy> proxyFactory = null,
            bool attachLiveRows = true,
            bool deferProxyCreation = false,
            IGatewayCredentialStore gatewayCredentialStore = null)
        {
            DeviceType = deviceType;
            DeviceName = deviceName;
            CaptureType = captureType;
            IsReadOnly = readOnly;
            IsSelected = !readOnly;

            switch (captureType)
            {
                case CaptureType.WebProxy:
                    // The shared host lists are injected before Initialize hands them to the proxy.
                    CaptureController = new WebServiceDeviceCaptureController(
                        deviceName,
                        deviceType,
                        readOnly,
                        ProxyPortPool.Shared,
                        hostListPolicy: hostListPolicy,
                        proxyFactory: proxyFactory,
                        gatewayCredentialStore: gatewayCredentialStore);
                    break;
                case CaptureType.NetworkTrace:
                    CaptureController = new NetworkTraceCaptureController(deviceName, deviceType);
                    break;
                default:
                    throw new NotImplementedException($"Unknown capture type: {captureType}");

            }

            if (serializedParameters != null)
            {
                (CaptureController.Parameters as ICaptureMethodParameters)
                    .DeserializeFrom((JsonElement)serializedParameters);
            }

            if (CaptureController is WebServiceDeviceCaptureController proxy)
            {
                proxy.Initialize(deferPortAllocation, deferProxyCreation);
            }
            else if (readOnly && !attachLiveRows && CaptureController is NetworkTraceCaptureController trace)
            {
                trace.InitializeReadOnly();
            }
            else if (CaptureController is NetworkTraceCaptureController network)
            {
                network.Initialize(attachLiveRows);
            }
            else
            {
                CaptureController.Initialize();
            }
            AssignDeviceColor();
        }

        public event PropertyChangedEventHandler PropertyChanged;
        public void RaisePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        // Screen readers name a capture tab after its item, so this matches the tab's label.
        public override string ToString() =>
            $"{DeviceName}: {CaptureTypeString}" +
            (IsReadOnly ? Localization.GetLocalizedString("CAPTURE_DEVICES_TAB_READONLY") : string.Empty);

        private void AssignDeviceColor()
        {
            int nameHash = DeviceName.GetHashCode();
            int r = ((((nameHash) & 0xFF) + 0xFF) >> 1) & 0xFF;
            int g = ((((nameHash >> 8) & 0xFF) + 0xFF) >> 1) & 0xFF;
            int b = ((((nameHash >> 16) & 0xFF) + 0xFF) >> 1) & 0xFF;
            DeviceColor = Color.FromArgb(0xFF, r, g, b);
        }
    }
}
