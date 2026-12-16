// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using XMAT.Operations;
using XMAT.Operations.AutoResponder;
using XMAT.Operations.Storage;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    // Ordered rule editor, preview, and captured-session import for one live capture.
    public partial class AutoResponderView : UserControl
    {
        public static readonly DependencyProperty RulesProperty = DependencyProperty.Register(
            nameof(Rules), typeof(AutoResponderRules), typeof(AutoResponderView),
            new PropertyMetadata(null, (view, _) => ((AutoResponderView)view).OnRulesChanged()));
        public static readonly DependencyProperty SelectedCaptureProperty = DependencyProperty.Register(
            nameof(SelectedCapture), typeof(ProxyConnectionModel), typeof(AutoResponderView),
            new PropertyMetadata(null, (view, _) => ((AutoResponderView)view).UpdateButtons()));

        private static readonly (AutoResponderMatchMode Mode, string Name, string PatternLabel)[] MatchModes =
        {
            (AutoResponderMatchMode.LegacyGlob, "AUTORESPONDER_MODE_GLOB", "AUTORESPONDER_PATTERN_GLOB"),
            (AutoResponderMatchMode.Exact, "AUTORESPONDER_MODE_EXACT", "AUTORESPONDER_PATTERN_EXACT"),
            (AutoResponderMatchMode.Contains, "AUTORESPONDER_MODE_CONTAINS", "AUTORESPONDER_PATTERN_CONTAINS"),
            (AutoResponderMatchMode.Not, "AUTORESPONDER_MODE_NOT", "AUTORESPONDER_PATTERN_NOT"),
            (AutoResponderMatchMode.Regex, "AUTORESPONDER_MODE_REGEX", "AUTORESPONDER_PATTERN_REGEX"),
        };

        // Preserve editor state while replacement rows restore selection.
        private bool _reselecting;
        private bool _loading;
        private bool _testing;
        private bool _saving;
        private AutoResponderSessionLoan _refusedDrag;
        // Context cancellation prevents stale Load/Save prompts, changes, and notices.
        private CancellationTokenSource _context = new();

        private const int MaxShownFileNameChars = 260;

        public AutoResponderRules Rules { get => (AutoResponderRules)GetValue(RulesProperty); set => SetValue(RulesProperty, value); }
        public ProxyConnectionModel SelectedCapture { get => (ProxyConnectionModel)GetValue(SelectedCaptureProperty); set => SetValue(SelectedCaptureProperty, value); }

        public static string RuleSwitchName => Text("AUTORESPONDER_RULE_SWITCH_NAME");

        // Test seam.
        [TestSeam]
        internal Func<string> ChooseLoadFile { get; set; }

        // Test seam.
        [TestSeam]
        internal Func<string> ChooseSaveFile { get; set; }

        // Test seam.
        [TestSeam]
        internal Func<string, string, bool> ConfirmSave { get; set; }

        // Test seam.
        [TestSeam]
        internal Func<string, Action<Stream>, CancellationToken, PrivateFilePublication> PublishRuleFile { get; set; }

        // Test seam.
        [TestSeam]
        internal Func<string, string, bool> ConfirmDestructive { get; set; }

        // Test seam.
        [TestSeam]
        internal Func<string, CancellationToken, OperationResult<AutoResponderRuleSet>> ReadRuleFile { get; set; }

        // Test seam.
        [TestSeam]
        internal Func<AutoResponderRuleSet, bool> FitsRuleFile { get; set; }

        // Test seams.
        [TestSeam]
        internal Func<string, CancellationToken, OperationResult<AutoResponderFarxImportResult>> ReadFarxFile { get; set; }

        [TestSeam]
        internal Func<AutoResponderRuleSet, CancellationToken, AutoResponderFarxExportResult> PlanFarxExport { get; set; }

        [TestSeam]
        internal Func<string, string, bool> ConfirmFarxReview { get; set; }

        public AutoResponderView()
        {
            InitializeComponent();
            EnabledBox.Content = Text("AUTORESPONDER_ENABLED");
            LocalNotFoundBox.Content = Text("AUTORESPONDER_LOCAL_404");
            HelpText.Text = Text("AUTORESPONDER_HELP");
            RulesLabel.Text = Text("AUTORESPONDER_RULES");
            ScenarioLabel.Text = Text("AUTORESPONDER_SCENARIO");
            MatchModeLabel.Text = Text("AUTORESPONDER_MATCH");
            foreach ((AutoResponderMatchMode mode, string name, _) in MatchModes)
                MatchModeBox.Items.Add(new ComboBoxItem { Content = Text(name), Tag = mode });
            SetMatchMode(AutoResponderMatchMode.LegacyGlob);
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
            MoveUpButton.Content = Text("AUTORESPONDER_MOVE_UP");
            MoveUpButton.ToolTip = Text("AUTORESPONDER_MOVE_UP_TIP");
            MoveDownButton.Content = Text("AUTORESPONDER_MOVE_DOWN");
            MoveDownButton.ToolTip = Text("AUTORESPONDER_MOVE_DOWN_TIP");
            RemoveButton.Content = Text("AUTORESPONDER_REMOVE");
            RemoveButton.ToolTip = Text("AUTORESPONDER_REMOVE_TIP");
            SaveButton.Content = Text("AUTORESPONDER_SAVE");
            LoadButton.Content = Text("AUTORESPONDER_LOAD");
            ScenarioBox.Items.Add(Text("AUTORESPONDER_CUSTOM"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_429"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_401"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_503"));
            ScenarioBox.Items.Add(Text("AUTORESPONDER_DELAYED"));
            ScenarioBox.SelectedIndex = 0;
            TestHeading.Text = Text("AUTORESPONDER_TEST_HEADING");
            TestNote.Text = Text("AUTORESPONDER_TEST_NOTE");
            TestMethodLabel.Text = Text("AUTORESPONDER_TEST_METHOD");
            TestUrlLabel.Text = Text("AUTORESPONDER_TEST_URL");
            TestButton.Content = Text("AUTORESPONDER_TEST");
            TestSelectedSessionButton.Content = Text("AUTORESPONDER_TEST_SESSION");
            Unloaded += (_, _) => EndContext();
            UpdateButtons();
        }

        private static string Text(string key, params object[] args) => Localization.GetLocalizedString(key, args);

        private static string Counted(string key, int count) => count == 1 ? Text(key + "_ONE") : Text(key, count);

        // Force live-region announcement even when text repeats.
        private static void Say(TextBlock region, string text)
        {
            region.Text = string.Empty;
            region.Text = text;
        }

        private void Notice(string text) => Say(NoticeText, text);

        private void ShowTestResult(string text) => Say(TestResultText, text);

        private static string Reason(ArgumentException exception)
        {
            string parameter = exception.ParamName == null ? null : $" (Parameter '{exception.ParamName}')";
            return parameter != null && exception.Message.EndsWith(parameter, StringComparison.Ordinal)
                ? exception.Message[..^parameter.Length]
                : exception.Message;
        }

        // Switching captures ends prior notices and I/O context.
        private void OnRulesChanged()
        {
            EndContext();
            NoticeText.Text = string.Empty;
            TestResultText.Text = string.Empty;
            UpdateButtons();
        }

        // End stale reads, but let an approved write finish unless XMAT closes.
        private void EndContext()
        {
            using CancellationTokenSource ended = _context;
            _context = new CancellationTokenSource();
            ended.Cancel();
        }

        private void UpdateButtons()
        {
            bool rules = Rules != null;
            int selected = RuleList.SelectedItems.Count;
            AddButton.IsEnabled = rules;
            SaveButton.IsEnabled = rules && !_saving;
            UpdateButton.IsEnabled = rules && selected == 1;
            MoveUpButton.IsEnabled = MoveDownButton.IsEnabled = RemoveButton.IsEnabled = rules && selected > 0;
            LoadButton.IsEnabled = rules && !_loading;
            TestButton.IsEnabled = rules && !_testing;
            TestSelectedSessionButton.IsEnabled = rules && !_testing && SelectedCapture != null;
        }

        private void Scenario_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ScenarioBox.SelectedIndex <= 0) return;
            var scenario = (AutoResponderScenario)(ScenarioBox.SelectedIndex - 1);
            AutoResponderRule preset = AutoResponderRule.FromScenario(scenario, "https://example.com/*");
            SetMatchMode(AutoResponderMatchMode.LegacyGlob);
            SetAction(AutoResponderAction.Respond);
            MethodBox.Text = preset.Method;
            StatusBox.Text = preset.Status.ToString(CultureInfo.InvariantCulture);
            HeadersBox.Text = preset.HeadersText;
            BodyBox.Text = preset.BodyText;
            Base64Box.IsChecked = false;
            DelayBox.Text = preset.DelayMilliseconds.ToString(CultureInfo.InvariantCulture);
        }

        private void RuleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateButtons();
            if (!_reselecting && RuleList.SelectedItems.Count == 1 && RuleList.SelectedItem is AutoResponderRule rule)
                ShowInEditor(rule);
        }

        private void ShowInEditor(AutoResponderRule rule)
        {
            ScenarioBox.SelectedIndex = 0;
            SetMatchMode(rule.MatchMode);
            PatternBox.Text = rule.Pattern;
            MethodBox.Text = rule.Method;
            SetAction(rule.Action);
            StatusBox.Text = rule.Status.ToString(CultureInfo.InvariantCulture);
            DelayBox.Text = rule.DelayMilliseconds.ToString(CultureInfo.InvariantCulture);
            HeadersBox.Text = rule.HeadersText;
            BodyBox.Text = rule.BodyText;
            Base64Box.IsChecked = rule.BodyIsBase64;
            NoticeText.Text = string.Empty;
        }

        private void MatchMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            AutoResponderMatchMode mode = SelectedMatchMode;
            PatternLabel.Text = Text(MatchModes.First(entry => entry.Mode == mode).PatternLabel);
        }

        private AutoResponderMatchMode SelectedMatchMode =>
            MatchModeBox.SelectedItem is ComboBoxItem { Tag: AutoResponderMatchMode mode } ? mode : AutoResponderMatchMode.LegacyGlob;

        private void SetMatchMode(AutoResponderMatchMode mode) =>
            MatchModeBox.SelectedItem = MatchModeBox.Items.OfType<ComboBoxItem>().First(item => item.Tag is AutoResponderMatchMode candidate && candidate == mode);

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

        private AutoResponderRule ReadRule(
            Guid? id = null,
            bool enabled = true,
            AutoResponderMatchComparison comparison = AutoResponderMatchComparison.Native)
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
                bodyIsBase64, SelectedMatchMode, enabled, id, action, comparison);
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            AutoResponderRules rules = Rules;
            if (rules == null) return;
            try
            {
                AutoResponderRule rule = ReadRule();
                rules.Add(rule);
                Select(new[] { rule.Id });
                RuleList.ScrollIntoView(RuleList.SelectedItem);
                NoticeText.Text = string.Empty;
            }
            catch (ArgumentException ex) { Notice(Reason(ex)); }
        }

        private void Update_Click(object sender, RoutedEventArgs e)
        {
            AutoResponderRules rules = Rules;
            if (rules == null || RuleList.SelectedItems.Count != 1 || RuleList.SelectedItem is not AutoResponderRule selected)
            {
                Notice(Text("AUTORESPONDER_SELECT_RULE"));
                return;
            }

            try
            {
                AutoResponderRule updated = ReadRule(selected.Id, selected.Enabled,
                    selected.MatchMode == SelectedMatchMode
                        ? selected.MatchComparison
                        : AutoResponderMatchComparison.Native);
                KeepingSelection(() => rules.Replace(selected, updated));
                NoticeText.Text = string.Empty;
            }
            catch (ArgumentException ex) { Notice(Reason(ex)); }
        }

        private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);

        private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

        private void Remove_Click(object sender, RoutedEventArgs e) => RemoveSelected();

        // Check-box and UI Automation toggles affect only that row; binding refresh events are ignored.
        private void RuleEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox { DataContext: AutoResponderRule rule } box) return;
            bool enabled = box.IsChecked == true;
            if (enabled == rule.Enabled) return;
            // A refused change shows the rule's state again, without replacing the box's one-way binding.
            if (!SetEnabled(new[] { rule }, enabled))
                box.SetCurrentValue(ToggleButton.IsCheckedProperty, rule.Enabled);
        }

        private void RuleList_PreviewKeyDown(object sender, KeyEventArgs e) =>
            e.Handled = HandleRuleKey(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers);

        // A focused unselected row becomes the sole target before a keyboard action.
        internal bool HandleRuleKey(Key key, ModifierKeys modifiers)
        {
            bool action = (key is Key.Space or Key.Delete && modifiers == ModifierKeys.None) ||
                (key is Key.Up or Key.Down && modifiers == ModifierKeys.Alt);
            if (!action) return false;
            if (FocusedRuleItem() is { IsSelected: false } focused)
                RuleList.SelectedItem = focused.DataContext;

            switch (key)
            {
                case Key.Space:
                    AutoResponderRule[] selected = SelectedRules();
                    if (selected.Length > 0) SetEnabled(selected, !selected.All(rule => rule.Enabled));
                    break;
                case Key.Up or Key.Down:
                    MoveSelected(key == Key.Up ? -1 : 1);
                    break;
                default:
                    RemoveSelected();
                    break;
            }

            return true;
        }

        private ListBoxItem FocusedRuleItem() =>
            Keyboard.FocusedElement is ListBoxItem { DataContext: AutoResponderRule } item &&
            ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), RuleList)
                ? item
                : null;

        private AutoResponderRule[] SelectedRules()
        {
            var selected = new HashSet<AutoResponderRule>(RuleList.SelectedItems.OfType<AutoResponderRule>());
            return RuleList.Items.OfType<AutoResponderRule>().Where(selected.Contains).ToArray();
        }

        private bool SetEnabled(IReadOnlyList<AutoResponderRule> targets, bool enabled)
        {
            AutoResponderRules rules = Rules;
            if (rules == null) return false;
            try
            {
                KeepingSelection(() => rules.SetEnabled(targets, enabled));
                NoticeText.Text = string.Empty;
                return true;
            }
            catch (ArgumentException ex)
            {
                Notice(Reason(ex));
                return false;
            }
        }

        private void MoveSelected(int direction)
        {
            AutoResponderRules rules = Rules;
            AutoResponderRule[] selected = SelectedRules();
            if (rules == null || selected.Length == 0) return;
            try
            {
                KeepingSelection(() => rules.Move(selected, direction));
                RuleList.ScrollIntoView(direction < 0 ? selected[0] : selected[^1]);
            }
            catch (ArgumentException ex) { Notice(Reason(ex)); }
        }

        // After removal, move selection/focus to the next surviving row.
        private void RemoveSelected()
        {
            AutoResponderRules rules = Rules;
            AutoResponderRule[] selected = SelectedRules();
            if (rules == null || selected.Length == 0) return;
            if (selected.Length > 1 &&
                !Confirm(Text("AUTORESPONDER_REMOVE_QUESTION", selected.Length), Text("AUTORESPONDER_REMOVE_ACTION")))
                return;
            if (!ReferenceEquals(rules, Rules) || !IsEnabled) return;

            bool hadFocus = RuleList.IsKeyboardFocusWithin;
            int first = Math.Max(0, RuleList.Items.IndexOf(selected[0]));
            rules.RemoveRange(selected);
            NoticeText.Text = string.Empty;
            if (RuleList.Items.Count == 0)
            {
                if (hadFocus) RuleList.Focus();
                return;
            }

            var next = (AutoResponderRule)RuleList.Items[Math.Min(first, RuleList.Items.Count - 1)];
            RuleList.SelectedItem = next;
            if (hadFocus) FocusRule(next.Id);
        }

        // Restore selection and focus by stable rule ID without changing the editor.
        private void KeepingSelection(Action change)
        {
            Guid[] selected = RuleList.SelectedItems.OfType<AutoResponderRule>().Select(rule => rule.Id).ToArray();
            Guid? focused = FocusedRuleItem()?.DataContext is AutoResponderRule rule ? rule.Id : null;
            try
            {
                _reselecting = true;
                change();
            }
            finally
            {
                Select(selected);
                _reselecting = false;
                UpdateButtons();
                if (focused is Guid id) FocusRule(id);
            }
        }

        private void Select(IEnumerable<Guid> ids)
        {
            var wanted = new HashSet<Guid>(ids);
            bool reselecting = _reselecting;
            _reselecting = true;
            try
            {
                RuleList.UnselectAll();
                foreach (AutoResponderRule rule in RuleList.Items.OfType<AutoResponderRule>().Where(rule => wanted.Contains(rule.Id)).ToArray())
                    RuleList.SelectedItems.Add(rule);
            }
            finally { _reselecting = reselecting; }
            UpdateButtons();
        }

        private void FocusRule(Guid id)
        {
            AutoResponderRule rule = RuleList.Items.OfType<AutoResponderRule>().FirstOrDefault(candidate => candidate.Id == id);
            if (rule == null) return;
            RuleList.ScrollIntoView(rule);
            RuleList.UpdateLayout();
            (RuleList.ItemContainerGenerator.ContainerFromItem(rule) as ListBoxItem)?.Focus();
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
                NoticeText.Text = string.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { Notice(ex.Message); }
        }

        private void CapturedResponse_Click(object sender, RoutedEventArgs e)
        {
            ProxyConnectionModel capture = SelectedCapture;
            if (!AutoResponderRule.TryCreateFromCapturedResponse(capture, out AutoResponderRule rule, out bool hasTransferEncoding))
            {
                Notice(Text(hasTransferEncoding ? "AUTORESPONDER_CAPTURE_FRAMED" : "AUTORESPONDER_CAPTURE_INVALID"));
                return;
            }
            // A capture-derived draft must not overwrite an unrelated selection.
            RuleList.UnselectAll();
            ScenarioBox.SelectedIndex = 0;
            SetMatchMode(rule.MatchMode);
            SetAction(AutoResponderAction.Respond);
            PatternBox.Text = rule.Pattern;
            MethodBox.Text = rule.Method;
            StatusBox.Text = rule.Status.ToString(CultureInfo.InvariantCulture);
            DelayBox.Text = "0";
            HeadersBox.Text = rule.HeadersText;
            BodyBox.Text = rule.BodyText;
            Base64Box.IsChecked = rule.BodyIsBase64;
            Notice(Text("AUTORESPONDER_CAPTURE_LOADED"));
        }

        private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

        // Save requires explicit sensitive-data consent and create-only private publication;
        // stale contexts stay silent.
        internal async Task SaveAsync()
        {
            AutoResponderRules rules = Rules;
            if (rules == null || _saving) return;
            CancellationToken context = _context.Token;
            AutoResponderRuleSet frozen = rules.Published(out _);
            _saving = true;
            UpdateButtons();
            try
            {
                string path = (ChooseSaveFile ?? ChooseRuleFileToSave)();
                if (string.IsNullOrEmpty(path) || context.IsCancellationRequested) return;
                bool farx = Path.GetExtension(path).Equals(".farx", StringComparison.OrdinalIgnoreCase);
                byte[] content;
                if (farx)
                {
                    Func<AutoResponderRuleSet, CancellationToken, AutoResponderFarxExportResult> plan =
                        PlanFarxExport ?? AutoResponderFarxOperation.Export;
                    AutoResponderFarxExportResult export;
                    try
                    {
                        export = await Task.Run(() => plan(frozen, context));
                    }
                    catch (OperationCanceledException) when (context.IsCancellationRequested)
                    {
                        return;
                    }
                    if (context.IsCancellationRequested) return;
                    string review = FarxReviewText(export.Entries, frozen.HasEnabledUnresolved, exporting: true);
                    if (!export.CanPublish || export.Content == null)
                    {
                        Notice(review + " " + Text(export.FailureCode == "farx.output-limit"
                            ? "AUTORESPONDER_SAVE_TOO_LARGE"
                            : "AUTORESPONDER_FARX_EXPORT_BLOCKED"));
                        return;
                    }
                    bool reviewed = ConfirmFarx(review, Text("AUTORESPONDER_FARX_EXPORT_ACTION"));
                    if (context.IsCancellationRequested) return;
                    if (!reviewed)
                    {
                        Notice(Text("AUTORESPONDER_SAVE_CANCELLED"));
                        return;
                    }
                    content = export.Content;
                }
                else
                {
                    content = await Task.Run(() =>
                        AutoResponderRules.Serialize(frozen) is string json ? Encoding.UTF8.GetBytes(json) : null);
                    if (context.IsCancellationRequested) return;
                    if (content == null)
                    {
                        Notice(Text("AUTORESPONDER_SAVE_TOO_LARGE"));
                        return;
                    }
                }

                string name = UntrustedText.Show(Path.GetFileName(path), MaxShownFileNameChars);
                bool consented = (ConfirmSave ?? AskToSave)(Text("AUTORESPONDER_SAVE_WARNING", name), Text("AUTORESPONDER_SAVE_ACTION"));
                if (context.IsCancellationRequested) return;
                if (!consented)
                {
                    Notice(Text("AUTORESPONDER_SAVE_CANCELLED"));
                    return;
                }

                Func<string, Action<Stream>, CancellationToken, PrivateFilePublication> publish =
                    PublishRuleFile ?? PrivateFilePublisher.Publish;
                using var cancellation = new CancellationTokenSource();
                CancellationToken token = cancellation.Token;
                void Cancel(object sender, EventArgs e) => cancellation.Cancel();
                PrivateFilePublication published;
                Dispatcher.ShutdownStarted += Cancel;
                try
                {
                    published = await Task.Run(() => publish(path, stream => stream.Write(content), token));
                }
                finally
                {
                    Dispatcher.ShutdownStarted -= Cancel;
                }

                if (!context.IsCancellationRequested) Notice(SaveResultText(published, name));
            }
            finally
            {
                _saving = false;
                UpdateButtons();
            }
        }

        // The save destination is create-only.
        private string ChooseRuleFileToSave()
        {
            var dialog = new SaveFileDialog
            {
                Filter = "XMAT rules (*.json)|*.json|Fiddler AutoResponder (*.farx)|*.farx",
                FileName = "xmat-rules.json",
                DefaultExt = "json",
                AddExtension = true,
                OverwritePrompt = false,
            };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        }

        private bool AskToSave(string question, string action) =>
            MessageWindow.Show(Window.GetWindow(this), question, Text("AUTORESPONDER_TITLE"), MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No, new MessageLabels(action)) == MessageBoxResult.Yes;

        private static string SaveResultText(PrivateFilePublication published, string name) => published switch
        {
            PrivateFilePublication.Published => Text("AUTORESPONDER_SAVED", name),
            PrivateFilePublication.Exists => Text("AUTORESPONDER_SAVE_EXISTS", name),
            PrivateFilePublication.Unsupported => Text("AUTORESPONDER_SAVE_UNSUPPORTED"),
            PrivateFilePublication.Cancelled => Text("AUTORESPONDER_SAVE_CANCELLED"),
            PrivateFilePublication.CleanupFailed => Text("AUTORESPONDER_SAVE_CLEANUP_FAILED"),
            _ => Text("AUTORESPONDER_SAVE_FAILED"),
        };

        private async void Load_Click(object sender, RoutedEventArgs e) => await LoadAsync();

        // Load is bounded and atomic, keeps AutoResponder off, and abandons stale contexts without prompting.
        internal async Task LoadAsync()
        {
            AutoResponderRules rules = Rules;
            if (rules == null || _loading || !IsEnabled) return;
            CancellationToken context = _context.Token;
            string path = (ChooseLoadFile ?? ChooseRuleFile)();
            if (string.IsNullOrEmpty(path) || context.IsCancellationRequested || !IsEnabled) return;

            bool farx = Path.GetExtension(path).Equals(".farx", StringComparison.OrdinalIgnoreCase);
            OperationResult<AutoResponderRuleSet> loaded = null;
            OperationResult<AutoResponderFarxImportResult> farxLoaded = null;
            _loading = true;
            UpdateButtons();
            try
            {
                if (farx)
                {
                    Func<string, CancellationToken, OperationResult<AutoResponderFarxImportResult>> read =
                        ReadFarxFile ?? AutoResponderFarxOperation.ImportFile;
                    farxLoaded = await Task.Run(() => read(path, context));
                }
                else
                {
                    Func<string, CancellationToken, OperationResult<AutoResponderRuleSet>> read =
                        ReadRuleFile ?? AutoResponderRuleFileReader.Read;
                    loaded = await Task.Run(() => read(path, context));
                }
            }
            finally
            {
                _loading = false;
                UpdateButtons();
            }

            if (context.IsCancellationRequested || !IsEnabled) return;
            if (farx && !farxLoaded.Succeeded || !farx && !loaded.Succeeded)
            {
                IReadOnlyList<OperationDiagnostic> diagnostics = farx
                    ? farxLoaded.Diagnostics
                    : loaded.Diagnostics;
                Notice(Text(diagnostics.Any(diagnostic => diagnostic.Code is
                    "autoresponder.rules.invalid" or "autoresponder.farx.invalid")
                    ? "AUTORESPONDER_LOAD_INVALID"
                    : "AUTORESPONDER_LOAD_UNREADABLE"));
                return;
            }

            AutoResponderRuleSet staged = farx ? farxLoaded.Value.Rules : loaded.Value;
            IReadOnlyList<AutoResponderFarxEntryReport> farxEntries = farx
                ? farxLoaded.Value.Entries
                : staged.Farx is { Reviewed: false } preservation
                    ? preservation.Entries.Select(entry =>
                        new AutoResponderFarxEntryReport(
                            entry.OriginalIndex, entry.Disposition, entry.ReasonCode, entry.NoteCode)).ToArray()
                    : null;
            string question = (staged.Rules.Count == 0
                ? Text("AUTORESPONDER_LOAD_QUESTION_NONE")
                : Counted("AUTORESPONDER_LOAD_QUESTION", staged.Rules.Count)) +
                (staged.LocalNotFound ? " " + Text("AUTORESPONDER_LOAD_404") : string.Empty);
            if (farxEntries != null)
            {
                question = FarxReviewText(farxEntries, staged.HasEnabledUnresolved, exporting: false) +
                    " " + question;
                if (!ConfirmFarx(question, Text("AUTORESPONDER_FARX_IMPORT_ACTION")) ||
                    context.IsCancellationRequested || !IsEnabled)
                    return;
                staged = staged.WithFarxReviewed();
            }
            else if (!Confirm(question, Text("AUTORESPONDER_LOAD_ACTION")) ||
                     context.IsCancellationRequested || !IsEnabled)
                return;

            rules.ApplyImportInactive(staged);
            Notice(farxEntries != null
                ? Text("AUTORESPONDER_FARX_LOADED",
                    Counted("AUTORESPONDER_FARX_LOADED_CONVERTED",
                        farxEntries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Converted)),
                    Counted("AUTORESPONDER_FARX_LOADED_APPROXIMATED",
                        farxEntries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Approximated)),
                    Counted("AUTORESPONDER_FARX_LOADED_UNSUPPORTED",
                        farxEntries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Unsupported)))
                : staged.Rules.Count == 0
                    ? Text("AUTORESPONDER_LOADED_NONE")
                    : Counted("AUTORESPONDER_LOADED", staged.Rules.Count));
        }

        private string ChooseRuleFile()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "XMAT rules and Fiddler AutoResponder (*.json;*.farx)|*.json;*.farx|" +
                    "XMAT rules (*.json)|*.json|Fiddler AutoResponder (*.farx)|*.farx"
            };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        }

        private bool Confirm(string question, string action) =>
            ConfirmDestructive?.Invoke(question, action) ??
            MessageWindow.Show(Window.GetWindow(this), question, Text("AUTORESPONDER_TITLE"), MessageBoxButton.OKCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel, new MessageLabels(action, IsDestructive: true)) == MessageBoxResult.OK;

        private bool ConfirmFarx(string question, string action) =>
            ConfirmFarxReview?.Invoke(question, action) ?? Confirm(question, action);

        private static string FarxReviewText(
            IReadOnlyList<AutoResponderFarxEntryReport> entries, bool indeterminate, bool exporting)
        {
            int converted = entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Converted);
            int approximated = entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Approximated);
            int unsupported = entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Unsupported);
            string text = Text(exporting ? "AUTORESPONDER_FARX_EXPORT_REVIEW" : "AUTORESPONDER_FARX_IMPORT_REVIEW",
                Counted("AUTORESPONDER_FARX_CONVERTED", converted),
                Counted(exporting
                    ? "AUTORESPONDER_FARX_EXPORT_APPROXIMATED"
                    : "AUTORESPONDER_FARX_IMPORT_APPROXIMATED", approximated),
                Counted(exporting
                    ? "AUTORESPONDER_FARX_EXPORT_UNSUPPORTED"
                    : "AUTORESPONDER_FARX_IMPORT_UNSUPPORTED", unsupported));
            var reasons = entries.Select(entry => entry.ReasonCode)
                .Concat(entries.Where(entry => entry.NoteCode != null).Select(entry => entry.NoteCode))
                .GroupBy(code => code, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .ToArray();
            string shownReasons = string.Join(", ", reasons.Select(group =>
                $"{UntrustedText.Show(group.Key, 128)} ({group.Count().ToString(CultureInfo.CurrentCulture)})"));
            if (reasons.Length != 0)
                text += " " + Text("AUTORESPONDER_FARX_REASONS", shownReasons);
            return indeterminate ? text + " " + Text("AUTORESPONDER_FARX_INDETERMINATE") : text;
        }

        private async void Test_Click(object sender, RoutedEventArgs e) => await TestAsync();

        private async void TestSelectedSession_Click(object sender, RoutedEventArgs e)
        {
            ProxyConnectionModel capture = SelectedCapture;
            string url = null;
            try
            {
                if (capture != null) url = RequestReplayDraft.CaptureUrl(capture);
            }
            catch (Exception ex) when (ex is UriFormatException or ArgumentException)
            {
                url = null;
            }

            if (url == null || string.IsNullOrEmpty(capture.Method))
            {
                ShowTestResult(Text("AUTORESPONDER_TEST_NO_SESSION"));
                return;
            }

            TestMethodBox.Text = capture.Method;
            TestUrlBox.Text = url;
            await TestAsync();
        }

        // Preview uses shared matching as if enabled and never sends or runs other policy.
        internal async Task TestAsync()
        {
            AutoResponderRules rules = Rules;
            if (rules == null || _testing) return;
            string method = TestMethodBox.Text.Trim();
            if (method.Length == 0 || !Uri.TryCreate(TestUrlBox.Text.Trim(), UriKind.Absolute, out Uri url))
            {
                ShowTestResult(Text("AUTORESPONDER_TEST_INVALID"));
                return;
            }

            AutoResponderRuleSet published = rules.Published(out bool enabled);
            OperationResult<AutoResponderRulesResult> result;
            _testing = true;
            UpdateButtons();
            try
            {
                result = await new AutoResponderRulesOperation().ExecuteAsync(
                    new AutoResponderRulesRequest(null, url, method, Rules: published), OperationContext.None, CancellationToken.None);
            }
            finally
            {
                _testing = false;
                UpdateButtons();
            }

            if (!ReferenceEquals(rules, Rules)) return;
            ShowTestResult(result.Succeeded ? TestOutcome(published, result.Value, enabled) : Text("AUTORESPONDER_TEST_INVALID"));
        }

        internal static string TestOutcome(AutoResponderRuleSet rules, AutoResponderRulesResult result, bool enabled)
        {
            if (result.Verdict == "indeterminate")
                return Text("AUTORESPONDER_TEST_INDETERMINATE");
            AutoResponderRule matched = result.MatchedRuleIndex is int index &&
                index >= 1 && index <= rules.Rules.Count
                    ? rules.Rules[index - 1]
                    : null;
            string outcome = matched != null
                ? Text("AUTORESPONDER_TEST_MATCH", result.MatchedRuleIndex,
                    AutoResponderRuleDescriptionConverter.Describe(matched))
                : Text(result.Action == "local404" ? "AUTORESPONDER_TEST_LOCAL_404" : "AUTORESPONDER_TEST_PASSTHROUGH");
            return enabled ? outcome : outcome + " " + Text("AUTORESPONDER_TEST_OFF");
        }

        // Oversized session drags are refused once per drag.
        private void RuleList_DragOver(object sender, DragEventArgs e)
        {
            AutoResponderSessionLoan loan = CanTakeSessions ? AutoResponderSessionDrag.Peek(e.Data) : null;
            e.Effects = loan is { TooMany: false } ? DragDropEffects.Copy : DragDropEffects.None;
            if (loan is { TooMany: true } && !ReferenceEquals(loan, _refusedDrag))
            {
                _refusedDrag = loan;
                Notice(Text("AUTORESPONDER_SESSIONS_TOO_MANY", AutoResponderSessionRulesOperation.MaximumSessions));
            }

            e.Handled = true;
        }

        private async void RuleList_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (!CanTakeSessions) return;
            IReadOnlyList<ProxyConnectionModel> sessions = AutoResponderSessionDrag.Take(e.Data);
            if (sessions != null) await AddRulesFromSessionsAsync(sessions);
        }

        private bool CanTakeSessions => Rules != null && IsEnabled;

        // Shared conversion creates disabled exact-response rules; addition is all-or-none and reports omissions/size.
        internal async Task AddRulesFromSessionsAsync(IReadOnlyList<ProxyConnectionModel> sessions)
        {
            AutoResponderRules rules = Rules;
            if (!CanTakeSessions || sessions == null || sessions.Count == 0) return;
            if (sessions.Count > AutoResponderSessionRulesOperation.MaximumSessions)
            {
                Notice(Text("AUTORESPONDER_SESSIONS_TOO_MANY", AutoResponderSessionRulesOperation.MaximumSessions));
                return;
            }

            // Snapshot live rows on the UI thread before background conversion.
            ProxyConnectionModel[] copies = sessions.Select(session => new ProxyConnectionModel(session)).ToArray();
            OperationResult<AutoResponderSessionRulesResult> result = await new AutoResponderSessionRulesOperation().ExecuteAsync(
                new AutoResponderSessionRulesRequest(copies, SkipIneligible: true), OperationContext.None, CancellationToken.None);
            if (!ReferenceEquals(rules, Rules) || !CanTakeSessions) return;
            if (!result.Succeeded)
            {
                Notice(Text("AUTORESPONDER_SESSIONS_FAILED"));
                return;
            }

            IReadOnlyList<AutoResponderRule> drafts = result.Value.Drafts;
            int skipped = result.Value.Skipped;
            if (drafts.Count == 0)
            {
                Notice(Counted("AUTORESPONDER_SESSIONS_NONE", skipped));
                return;
            }

            try
            {
                rules.AddRange(drafts);
            }
            catch (ArgumentException)
            {
                Notice(Text("AUTORESPONDER_SESSIONS_FULL"));
                return;
            }

            Select(drafts.Select(draft => draft.Id));
            if (RuleList.SelectedItems.Count == 1 && RuleList.SelectedItem is AutoResponderRule added) ShowInEditor(added);
            RuleList.ScrollIntoView(RuleList.SelectedItems.OfType<AutoResponderRule>().FirstOrDefault());
            string notice = Counted("AUTORESPONDER_SESSIONS_ADDED", drafts.Count) +
                (skipped == 0 ? string.Empty : " " + Counted("AUTORESPONDER_SESSIONS_SKIPPED", skipped));
            Notice(notice);

            // Report oversize only if the checked rule revision and notice are still current.
            AutoResponderRuleSet frozen = rules.Published(out _);
            Func<AutoResponderRuleSet, bool> fitsRuleFile = FitsRuleFile ?? FitsInRuleFile;
            bool fits = await Task.Run(() => fitsRuleFile(frozen));
            if (!fits && ReferenceEquals(rules, Rules) && rules.IsCurrent(frozen) && NoticeText.Text == notice)
                Notice(notice + " " + Text("AUTORESPONDER_RULES_TOO_LARGE"));
        }

        private static bool FitsInRuleFile(AutoResponderRuleSet rules) => AutoResponderRules.Serialize(rules) != null;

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
