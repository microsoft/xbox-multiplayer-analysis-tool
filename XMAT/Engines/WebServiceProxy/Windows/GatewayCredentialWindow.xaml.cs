// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Security;
using System.Linq;
using System.Windows;

namespace XMAT.WebServiceCapture
{
    public partial class GatewayCredentialWindow : Window
    {
        internal GatewayCredentialWindow(string endpoint)
        {
            InitializeComponent();
            Title = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_TITLE");
            AliasLabel.Content = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_ALIAS");
            EndpointLabel.Content = Localization.GetLocalizedString("GATEWAY_ENDPOINT");
            UserNameLabel.Content = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_USERNAME");
            PasswordLabel.Content = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_PASSWORD");
            AddButton.Content = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_ADD");
            CancelButton.Content = Localization.GetLocalizedString("CANCEL");
            EndpointText.Text = endpoint ?? string.Empty;
        }

        internal string Alias => AliasText.Text;
        internal string Endpoint => EndpointText.Text;
        internal string UserName => UserNameText.Text;
        internal SecureString Password
        {
            get
            {
                using SecureString current = PasswordText.SecurePassword;
                SecureString copy = current.Copy();
                PasswordText.Clear();
                return copy;
            }
        }

        internal void ClearSensitiveFields()
        {
            UserNameText.Clear();
            PasswordText.Clear();
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            using SecureString password = PasswordText.SecurePassword;
            if (string.IsNullOrWhiteSpace(Alias) || string.IsNullOrEmpty(UserName) || UserName.Contains(':') ||
                UserName.Any(character => char.IsControl(character) || character > byte.MaxValue) ||
                password.Length == 0 ||
                !GatewayEndpoint.TryCreate(Endpoint, out GatewayEndpoint endpoint) ||
                !endpoint.IsTls)
            {
                ValidationMessage.Text = Localization.GetLocalizedString("GATEWAY_CREDENTIAL_VALIDATION");
                return;
            }
            DialogResult = true;
        }
    }
}
