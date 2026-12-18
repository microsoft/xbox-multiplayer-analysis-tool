// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using XMAT.SharedInterfaces;

namespace XMAT.WebServiceCapture
{
    public partial class UpstreamGatewayWindow : Window
    {
        private readonly ICaptureGatewayOperations _operations;
        private readonly ObservableCollection<CredentialChoice> _credentials = new();
        private CancellationTokenSource _credentialAddCancellation;
        private bool _credentialAddBusy;
        private bool _closeAfterCredentialAdd;

        internal UpstreamGatewayWindow(
            CaptureGatewaySettings settings,
            IReadOnlyList<GatewayCredentialMetadata> credentials,
            ICaptureGatewayOperations operations)
        {
            ArgumentNullException.ThrowIfNull(settings);
            _operations = operations ?? throw new ArgumentNullException(nameof(operations));
            InitializeComponent();
            Title = Localization.GetLocalizedString("GATEWAY_WINDOW_TITLE");
            Introduction.Text = Localization.GetLocalizedString("GATEWAY_INTRODUCTION");
            DirectChoice.Content = Localization.GetLocalizedString("GATEWAY_DIRECT");
            UpstreamChoice.Content = Localization.GetLocalizedString("GATEWAY_UPSTREAM");
            EndpointLabel.Content = Localization.GetLocalizedString("GATEWAY_ENDPOINT");
            CredentialLabel.Content = Localization.GetLocalizedString("GATEWAY_CREDENTIAL");
            TimeoutLabel.Content = Localization.GetLocalizedString("GATEWAY_TIMEOUT");
            AddCredentialButton.Content = Localization.GetLocalizedString("GATEWAY_ADD_CREDENTIAL");
            Disclosure.Text = Localization.GetLocalizedString("GATEWAY_DISCLOSURE");
            ApplyButton.Content = Localization.GetLocalizedString("GATEWAY_APPLY");
            CancelButton.Content = Localization.GetLocalizedString("CANCEL");

            _credentials.Add(new(null, Localization.GetLocalizedString("GATEWAY_ANONYMOUS")));
            foreach (GatewayCredentialMetadata credential in credentials)
            {
                _credentials.Add(new(credential, $"{credential.Alias} — {credential.Endpoint}"));
            }
            CredentialChoice selected = _credentials.FirstOrDefault(item => item.Metadata?.Id == settings.CredentialId);
            if (selected == null && settings.CredentialId.HasValue)
            {
                selected = new(
                    null,
                    Localization.GetLocalizedString("GATEWAY_CREDENTIAL_MISSING", settings.CredentialId.Value),
                    Missing: true);
                _credentials.Add(selected);
            }
            Credential.ItemsSource = _credentials;
            Credential.SelectedItem = selected ?? _credentials[0];
            Endpoint.Text = settings.Endpoint ?? string.Empty;
            Timeout.Text = settings.ConnectTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            DirectChoice.IsChecked = settings.Kind == CaptureGatewayKind.Direct;
            UpstreamChoice.IsChecked = settings.Kind == CaptureGatewayKind.Upstream;
            UpdateFields();
        }

        internal CaptureGatewaySettings SelectedSettings { get; private set; }
        internal bool IsCredentialAddBusy => _credentialAddBusy;

        private void RouteChanged(object sender, RoutedEventArgs e) => UpdateFields();

        private void UpdateFields()
        {
            if (UpstreamFields == null)
            {
                return;
            }
            UpstreamFields.IsEnabled = UpstreamChoice.IsChecked == true;
        }

        private async void AddCredential_Click(object sender, RoutedEventArgs e)
        {
            if (_credentialAddBusy)
            {
                return;
            }
            char[] password = null;
            GatewayCredentialWindow dialog = null;
            try
            {
                dialog = new GatewayCredentialWindow(Endpoint.Text) { Owner = this };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }

                using SecureString securePassword = dialog.Password;
                password = CopyPassword(securePassword);
                string alias = dialog.Alias;
                string endpoint = dialog.Endpoint;
                string userName = dialog.UserName;
                dialog.ClearSensitiveFields();
                await ProvisionCredentialAsync(alias, endpoint, userName, password);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                ValidationMessage.Text = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_UNEXPECTED");
            }
            finally
            {
                if (password != null)
                {
                    Array.Clear(password);
                }
                dialog?.ClearSensitiveFields();
            }
        }

        internal async Task ProvisionCredentialAsync(
            string alias,
            string endpoint,
            string userName,
            ReadOnlyMemory<char> password)
        {
            if (_credentialAddBusy)
            {
                throw new InvalidOperationException("A gateway credential is already being added.");
            }
            using var cancellation = new CancellationTokenSource();
            _credentialAddCancellation = cancellation;
            SetCredentialAddBusy(true);
            try
            {
                (GatewayCredentialMetadata credential, CaptureGatewayFailure failure) =
                    await _operations.ProvisionBasicCredentialAsync(
                        alias,
                        endpoint,
                        userName,
                        password,
                        cancellation.Token);
                if (failure != CaptureGatewayFailure.None || credential == null)
                {
                    ValidationMessage.Text = failure == CaptureGatewayFailure.None
                        ? Localization.GetLocalizedString("GATEWAY_CREDENTIAL_UNEXPECTED")
                        : CaptureConnectionView.GatewayFailureMessage(failure);
                    return;
                }
                var choice = new CredentialChoice(credential, $"{credential.Alias} — {credential.Endpoint}");
                _credentials.Add(choice);
                Credential.SelectedItem = choice;
                Endpoint.Text = credential.Endpoint;
                ValidationMessage.Text = string.Empty;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                ValidationMessage.Text = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_UNEXPECTED");
            }
            finally
            {
                if (ReferenceEquals(_credentialAddCancellation, cancellation))
                {
                    _credentialAddCancellation = null;
                }
                SetCredentialAddBusy(false);
                if (_closeAfterCredentialAdd)
                {
                    _closeAfterCredentialAdd = false;
                    Close();
                }
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_credentialAddBusy)
            {
                e.Cancel = true;
                _closeAfterCredentialAdd = true;
                _credentialAddCancellation?.Cancel();
            }
            base.OnClosing(e);
        }

        private void SetCredentialAddBusy(bool busy)
        {
            _credentialAddBusy = busy;
            DirectChoice.IsEnabled = !busy;
            UpstreamChoice.IsEnabled = !busy;
            Endpoint.IsEnabled = !busy;
            Credential.IsEnabled = !busy;
            Timeout.IsEnabled = !busy;
            AddCredentialButton.IsEnabled = !busy;
            ApplyButton.IsEnabled = !busy;
            CancelButton.IsEnabled = true;
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (DirectChoice.IsChecked == true)
            {
                SelectedSettings = new(CaptureGatewayKind.Direct);
                DialogResult = true;
                return;
            }
            if (!int.TryParse(
                    Timeout.Text,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out int timeout))
            {
                ValidationMessage.Text = Localization.GetLocalizedString("GATEWAY_VALIDATION");
                return;
            }
            CredentialChoice selected = Credential.SelectedItem as CredentialChoice;
            if (selected?.Missing == true)
            {
                ValidationMessage.Text = Localization.GetLocalizedString("GATEWAY_VALIDATION");
                return;
            }
            GatewayCredentialMetadata credential = selected?.Metadata;
            var settings = new CaptureGatewaySettings(
                CaptureGatewayKind.Upstream,
                Endpoint.Text,
                credential == null ? CaptureGatewayAuthentication.None : CaptureGatewayAuthentication.Basic,
                credential?.Id,
                timeout);
            if (!UpstreamGatewayConfiguration.TryCreate(
                    settings.Endpoint,
                    (GatewayAuthenticationKind)settings.Authentication,
                    settings.CredentialId,
                    settings.ConnectTimeoutSeconds,
                    out UpstreamGatewayConfiguration configuration,
                    out _))
            {
                ValidationMessage.Text = Localization.GetLocalizedString("GATEWAY_VALIDATION");
                return;
            }
            if (credential != null &&
                !string.Equals(credential.Endpoint, configuration.Endpoint.Display, StringComparison.OrdinalIgnoreCase))
            {
                ValidationMessage.Text = Localization.GetLocalizedString("GATEWAY_VALIDATION");
                return;
            }
            SelectedSettings = new(
                CaptureGatewayKind.Upstream,
                configuration.Endpoint.Display,
                (CaptureGatewayAuthentication)configuration.Authentication,
                configuration.CredentialId,
                configuration.ConnectTimeoutSeconds);
            DialogResult = true;
        }

        private static char[] CopyPassword(SecureString password)
        {
            IntPtr pointer = IntPtr.Zero;
            try
            {
                pointer = Marshal.SecureStringToGlobalAllocUnicode(password);
                var result = new char[password.Length];
                for (int index = 0; index < result.Length; index++)
                {
                    result[index] = (char)Marshal.ReadInt16(pointer, index * sizeof(char));
                }
                return result;
            }
            finally
            {
                if (pointer != IntPtr.Zero)
                {
                    Marshal.ZeroFreeGlobalAllocUnicode(pointer);
                }
            }
        }

        private sealed record CredentialChoice(
            GatewayCredentialMetadata Metadata,
            string Display,
            bool Missing = false);
    }
}
