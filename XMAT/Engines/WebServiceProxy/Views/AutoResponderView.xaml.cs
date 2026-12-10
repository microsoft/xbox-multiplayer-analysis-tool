// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    public partial class AutoResponderView : UserControl
    {
        private AutoResponderMatchMode _newRuleMatchMode = AutoResponderMatchMode.LegacyGlob;

        public static readonly DependencyProperty RulesProperty = DependencyProperty.Register(
            nameof(Rules), typeof(AutoResponderRules), typeof(AutoResponderView));
        public static readonly DependencyProperty SelectedCaptureProperty = DependencyProperty.Register(
            nameof(SelectedCapture), typeof(ProxyConnectionModel), typeof(AutoResponderView));

        public AutoResponderRules Rules { get => (AutoResponderRules)GetValue(RulesProperty); set => SetValue(RulesProperty, value); }
        public ProxyConnectionModel SelectedCapture { get => (ProxyConnectionModel)GetValue(SelectedCaptureProperty); set => SetValue(SelectedCaptureProperty, value); }

        public AutoResponderView()
        {
            InitializeComponent();
            EnabledBox.Content = Text("AUTORESPONDER_ENABLED");
            HelpText.Text = Text("AUTORESPONDER_HELP");
            ScenarioLabel.Text = Text("AUTORESPONDER_SCENARIO");
            PatternLabel.Text = Text("AUTORESPONDER_PATTERN");
            MethodLabel.Text = Text("AUTORESPONDER_METHOD");
            ActionLabel.Text = Text("AUTORESPONDER_ACTION");
            ActionBox.Items.Add(new ComboBoxItem { Content = Text("AUTORESPONDER_ACTION_RESPOND"), Tag = AutoResponderAction.Respond });
            ActionBox.Items.Add(new ComboBoxItem { Content = Text("AUTORESPONDER_ACTION_DROP"), Tag = AutoResponderAction.Drop });
            ActionBox.Items.Add(new ComboBoxItem { Content = Text("AUTORESPONDER_ACTION_RESET"), Tag = AutoResponderAction.Reset });
            SetAction(AutoResponderAction.Respond);
            StatusLabel.Text = Text("AUTORESPONDER_STATUS");
            DelayLabel.Text = Text("AUTORESPONDER_DELAY");
            HeadersLabel.Text = Text("AUTORESPONDER_HEADERS");
            BodyLabel.Text = Text("AUTORESPONDER_BODY");
            Base64Box.Content = Text("AUTORESPONDER_BASE64");
            BodyFileButton.Content = Text("AUTORESPONDER_BODY_FILE");
            CapturedResponseButton.Content = Text("AUTORESPONDER_CAPTURED");
            AddButton.Content = Text("AUTORESPONDER_ADD");
            UpdateButton.Content = Text("AUTORESPONDER_UPDATE");
            RemoveButton.Content = Text("AUTORESPONDER_REMOVE");
            SaveButton.Content = Text("AUTORESPONDER_SAVE");
            LoadButton.Content = Text("AUTORESPONDER_LOAD");
            ScenarioBox.Items.Add(Text("AUTORESPONDER_CUSTOM"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_429"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_401"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_503"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_DELAYED"));
            ScenarioBox.SelectedIndex = 0;
        }

        private static string Text(string key) => Localization.GetLocalizedString(key);

        private void Scenario_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ScenarioBox.SelectedIndex <= 0) return;
            var scenario = (AutoResponderScenario)(ScenarioBox.SelectedIndex - 1);
            AutoResponderRule preset = AutoResponderRule.FromScenario(scenario, "https://example.com/*");
            SetAction(AutoResponderAction.Respond);
            MethodBox.Text = preset.Method;
            StatusBox.Text = preset.Status.ToString(CultureInfo.InvariantCulture);
            HeadersBox.Text = preset.HeadersText;
            BodyBox.Text = preset.BodyText;
            Base64Box.IsChecked = false;
            DelayBox.Text = preset.DelayMilliseconds.ToString(CultureInfo.InvariantCulture);
            _newRuleMatchMode = AutoResponderMatchMode.LegacyGlob;
        }

        private void RuleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RuleList.SelectedItem is not AutoResponderRule rule) return;
            ScenarioBox.SelectedIndex = 0;
            PatternBox.Text = rule.Pattern;
            MethodBox.Text = rule.Method;
            SetAction(rule.Action);
            StatusBox.Text = rule.Status.ToString(CultureInfo.InvariantCulture);
            DelayBox.Text = rule.DelayMilliseconds.ToString(CultureInfo.InvariantCulture);
            HeadersBox.Text = rule.HeadersText;
            BodyBox.Text = rule.BodyText;
            Base64Box.IsChecked = rule.BodyIsBase64;
            _newRuleMatchMode = rule.MatchMode;
            ErrorText.Text = string.Empty;
        }

        private void Action_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            bool response = SelectedAction == AutoResponderAction.Respond;
            StatusLabel.IsEnabled = StatusBox.IsEnabled = response;
            HeadersLabel.IsEnabled = HeadersBox.IsEnabled = response;
            BodyLabel.IsEnabled = BodyBox.IsEnabled = response;
            Base64Box.IsEnabled = BodyFileButton.IsEnabled = CapturedResponseButton.IsEnabled = response;
        }

        private AutoResponderAction SelectedAction =>
            ActionBox.SelectedItem is ComboBoxItem { Tag: AutoResponderAction action }
                ? action
                : AutoResponderAction.Respond;

        private void SetAction(AutoResponderAction action)
        {
            foreach (ComboBoxItem item in ActionBox.Items)
            {
                if (item.Tag is AutoResponderAction candidate && candidate == action)
                {
                    ActionBox.SelectedItem = item;
                    return;
                }
            }
        }

        private AutoResponderRule ReadRule(Guid? id = null, AutoResponderMatchMode matchMode = AutoResponderMatchMode.LegacyGlob, bool enabled = true)
        {
            AutoResponderAction action = SelectedAction;
            if (!int.TryParse(DelayBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int delay))
                throw new ArgumentException(Text("AUTORESPONDER_INVALID_NUMBER"));
            int status = 0;
            string headers = string.Empty;
            string body = string.Empty;
            bool bodyIsBase64 = false;
            if (action == AutoResponderAction.Respond)
            {
                if (!int.TryParse(StatusBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out status))
                    throw new ArgumentException(Text("AUTORESPONDER_INVALID_NUMBER"));
                headers = HeadersBox.Text;
                body = BodyBox.Text;
                bodyIsBase64 = Base64Box.IsChecked == true;
            }
            return new AutoResponderRule(PatternBox.Text, MethodBox.Text.Trim(), status, headers, body, delay,
                bodyIsBase64, matchMode, enabled, id, action);
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            if (Rules == null) return;
            try { Rules.Add(ReadRule(matchMode: _newRuleMatchMode)); ErrorText.Text = string.Empty; }
            catch (ArgumentException ex) { ErrorText.Text = ex.Message; }
        }

        private void Update_Click(object sender, RoutedEventArgs e)
        {
            if (Rules == null || RuleList.SelectedItem is not AutoResponderRule selected)
            { ErrorText.Text = Text("AUTORESPONDER_SELECT_RULE"); return; }
            try
            {
                AutoResponderRule updated = ReadRule(selected.Id, selected.MatchMode, selected.Enabled);
                Rules.Replace(selected, updated);
                RuleList.SelectedItem = updated;
                ErrorText.Text = string.Empty;
            }
            catch (ArgumentException ex) { ErrorText.Text = ex.Message; }
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (RuleList.SelectedItem is AutoResponderRule rule) Rules?.Remove(rule);
        }

        private void BodyFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog();
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                byte[] bytes = ReadFile(dialog.FileName, 1024 * 1024, "AUTORESPONDER_BODY_TOO_LARGE");
                BodyBox.Text = Convert.ToBase64String(bytes);
                Base64Box.IsChecked = true;
                ErrorText.Text = string.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { ErrorText.Text = ex.Message; }
        }

        private void CapturedResponse_Click(object sender, RoutedEventArgs e)
        {
            ProxyConnectionModel capture = SelectedCapture;
            if (!AutoResponderRule.TryCreateFromCapturedResponse(capture, out AutoResponderRule rule, out bool hasTransferEncoding))
            {
                ErrorText.Text = Text(hasTransferEncoding ? "AUTORESPONDER_CAPTURE_FRAMED" : "AUTORESPONDER_CAPTURE_INVALID");
                return;
            }
            // A capture-derived draft must not overwrite an unrelated selection.
            RuleList.SelectedItem = null;
            ScenarioBox.SelectedIndex = 0;
            SetAction(AutoResponderAction.Respond);
            PatternBox.Text = rule.Pattern;
            MethodBox.Text = rule.Method;
            StatusBox.Text = rule.Status.ToString(CultureInfo.InvariantCulture);
            DelayBox.Text = "0";
            HeadersBox.Text = rule.HeadersText;
            BodyBox.Text = rule.BodyText;
            Base64Box.IsChecked = rule.BodyIsBase64;
            _newRuleMatchMode = rule.MatchMode;
            ErrorText.Text = Text("AUTORESPONDER_CAPTURE_LOADED");
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (Rules == null) return;
            if (MessageWindow.Show(Window.GetWindow(this), Text("AUTORESPONDER_SAVE_WARNING"), Text("AUTORESPONDER_TITLE"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, new MessageLabels(Text("AUTORESPONDER_SAVE_ACTION"))) != MessageBoxResult.Yes) return;
            var dialog = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "xmat-rules.json" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try { File.WriteAllText(dialog.FileName, Rules.Export(), new UTF8Encoding(false)); ErrorText.Text = string.Empty; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { ErrorText.Text = ex.Message; }
        }

        private void Load_Click(object sender, RoutedEventArgs e)
        {
            if (Rules == null) return;
            var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            if (MessageWindow.Show(Window.GetWindow(this), Text("AUTORESPONDER_LOAD_WARNING"), Text("AUTORESPONDER_TITLE"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, new MessageLabels(Text("AUTORESPONDER_LOAD_ACTION"), IsDestructive: true)) != MessageBoxResult.Yes) return;
            try
            {
                byte[] bytes = ReadFile(dialog.FileName, 4 * 1024 * 1024, "AUTORESPONDER_FILE_TOO_LARGE");
                int start = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
                Rules.Import(new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start));
                ErrorText.Text = string.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { ErrorText.Text = ex.Message; }
        }

        private static byte[] ReadFile(string path, int limit, string errorKey)
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > limit) throw new ArgumentException(Text(errorKey));
            using var output = new MemoryStream();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (output.Length + count > limit) throw new ArgumentException(Text(errorKey));
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
    }
}
