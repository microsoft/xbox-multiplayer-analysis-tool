// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;

namespace XMAT.WebServiceCapture
{
    public partial class WebServiceDeviceCaptureController
    {
        internal const string GatewayConfigurationChanged = "GatewayConfiguration";

        internal sealed record GatewayParameterSnapshot(
            string Mode,
            string Endpoint,
            string Authentication,
            Guid? CredentialId,
            int? ConnectTimeoutSeconds,
            bool Malformed,
            CaptureGatewayConfiguration Configuration);

        internal GatewayParameterSnapshot SnapshotGatewayParameters() =>
            new(
                _parameters.GatewayMode,
                _parameters.GatewayEndpoint,
                _parameters.GatewayAuthentication,
                _parameters.GatewayCredentialId,
                _parameters.GatewayConnectTimeoutSeconds,
                _parameters.GetGatewaySettingsMalformed(),
                GatewayConfiguration);

        internal void RestoreGatewayParameters(GatewayParameterSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            DemandGatewayMutation();
            _parameters.GatewayMode = snapshot.Mode;
            _parameters.GatewayEndpoint = snapshot.Endpoint;
            _parameters.GatewayAuthentication = snapshot.Authentication;
            _parameters.GatewayCredentialId = snapshot.CredentialId;
            _parameters.GatewayConnectTimeoutSeconds = snapshot.ConnectTimeoutSeconds;
            _parameters.SetGatewaySettingsMalformed(snapshot.Malformed);
            NotifyGatewayConfigurationChanged();
        }

        internal GatewayCredentialFailure ValidateGatewayCredential()
        {
            if (GatewayConfiguration is not UpstreamGatewayConfiguration
                {
                    CredentialId: Guid credentialId
                } upstream)
            {
                return GatewayCredentialFailure.None;
            }
            GatewayCredentialFailure failure = _gatewayCredentialStore.Resolve(
                credentialId,
                upstream.Endpoint,
                out GatewayCredentialSnapshot credential);
            credential?.Dispose();
            return failure;
        }

        private void DemandGatewayMutation()
        {
            if (_readOnly || IsRunning || IsTransitioning || _startingProxy)
            {
                throw new InvalidOperationException(
                    "The capture gateway can only be changed on a writable, stopped capture.");
            }
        }

        private void NotifyGatewayConfigurationChanged()
        {
            RaisePropertyChange(GatewayConfigurationChanged);
            RaisePropertyChange(nameof(UsesUpstreamGateway));
            RaisePropertyChange(nameof(ShowsGatewayStatus));
            RaisePropertyChange(nameof(GatewayStatusText));
        }
    }
}
