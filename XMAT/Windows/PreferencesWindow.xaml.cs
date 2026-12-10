// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using XMAT.ApplicationServices;
using XMAT.Models;
using XMAT.SharedInterfaces;

namespace XMAT
{
    /// <summary>
    /// Interaction logic for PreferencesWindow.xaml
    /// </summary>
    public partial class PreferencesWindow : Window
    {
        private readonly CaptureAppModel _model;
        private readonly IApplicationPreferences _preferences;
        private readonly Func<Task> _saveSettings;
        private AppPreferencesModel _draft;
        private long _expectedRevision;
        private bool _saving;
        private bool _closed;

        public PreferencesWindow() : this(CaptureAppModel.AppModel) { }

        internal PreferencesWindow(CaptureAppModel model, IApplicationPreferences preferences = null, Func<Task> saveSettings = null)
        {
            _model = model;
            _preferences = preferences ?? model.ApplicationPreferences;
            _saveSettings = saveSettings ?? (() => CaptureAppSettings.SerializeAsync(model));
            InitializeComponent();

            ProxyTab.Header = Localization.GetLocalizedString("PREFS_PROXY_TAB");
            TraceTab.Header = Localization.GetLocalizedString("PREFS_TRACE_TAB");
            Cancel.Content = Localization.GetLocalizedString("PREFS_BUTTON_CLOSE");
            Save.Content = Localization.GetLocalizedString("PREFS_BUTTON_SAVE");
            PreferencesWindowTitle.Title = Localization.GetLocalizedString("PREFS_WINDOW_TITLE");
            GeneralTab.Header = Localization.GetLocalizedString("CTRL_PREF_GENERAL");
            LanguageLabel.Text = Localization.GetLocalizedString("CTRL_PREF_LANGUAGE");
            ThemeLabel.Text = Localization.GetLocalizedString("CTRL_PREF_THEME");
            LanguageRestart.Text = Localization.GetLocalizedString("CTRL_PREF_LANGUAGE_RESTART");
            VimKeysLabel.Text = Localization.GetLocalizedString("CTRL_PREF_VIM_KEYS");
            VimKeysCheck.ToolTip = Localization.GetLocalizedString("CTRL_PREF_VIM_KEYS_HELP");
            AutomationProperties.SetHelpText(VimKeysCheck, Localization.GetLocalizedString("CTRL_PREF_VIM_KEYS_HELP"));
            Save.IsEnabled = false;
            Loaded += (_, _) => SizeToContent = SizeToContent.Manual;
            Loaded += async (_, _) => await LoadDraftAsync();
            Closed += (_, _) => _closed = true;
        }

        private async Task LoadDraftAsync()
        {
            try
            {
                var snapshot = await _preferences.InspectAsync();
                if (_closed)
                    return;
                _expectedRevision = snapshot.Revision;
                _draft = ApplicationPreferences.CreateDraft(snapshot.Values);
                DataContext = _draft;
                LanguageChoice.ItemsSource = snapshot.Options.Languages;
                LanguageChoice.SelectedItem = snapshot.Values.Language;
                ThemeChoice.ItemsSource = snapshot.Options.Themes;
                ThemeChoice.SelectedItem = snapshot.Values.Theme;
                // Vim keys are not one of the preferences the service lists, so the draft has no value for them.
                VimKeysCheck.IsChecked = _model.PreferencesModel.VimKeys;
                Save.IsEnabled = !_saving;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                if (_closed)
                    return;
                Save.IsEnabled = false;
                MessageWindow.Show(this, Localization.GetLocalizedString("CTRL_PREF_UNAVAILABLE"), Title,
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        internal async Task<ApplicationPreferenceChange> SaveDraftAsync()
        {
            ProxyOptions.CommitPreferences();
            TraceOptions.CommitDraft();
            _draft.Language = LanguageChoice.SelectedItem as string;
            _draft.Theme = ThemeChoice.SelectedItem as string;

            // Vim keys are not one of the preferences the service applies, so they change only once it has taken the others,
            // and then go to the file in a write of their own. Until then the live settings keep the old choice, so that
            // anything else saved meanwhile, such as an agent's preference change, does not write a choice that may yet
            // be refused.
            bool vimKeys = VimKeysCheck.IsChecked == true;
            var result = await _preferences.ApplyAsync(
                _expectedRevision, ApplicationPreferences.ReadValues(_draft));

            var live = _model.PreferencesModel;
            if (live.VimKeys != vimKeys)
            {
                live.VimKeys = vimKeys;
                try
                {
                    await _saveSettings();
                    // That write is the whole of the live settings, the preferences the service applied included.
                    result = result with { Persisted = true, Failure = null };
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    result = result with { Persisted = false, Failure = AdministrationFailure.PersistenceFailed };
                }
            }

            VimSettings.Current.IsEnabled = vimKeys;
            await LoadDraftAsync();
            return result;
        }

        private async void Save_Executed(object sender, RoutedEventArgs e)
        {
            if (_saving || _draft == null)
                return;
            _saving = true;
            Save.IsEnabled = false;
            try
            {
                var result = await SaveDraftAsync();
                if (_closed)
                    return;
                var message = Localization.GetLocalizedString(
                    result.Persisted ? "PREFERENCES_SAVED_MESSAGE" : "CTRL_PREF_COMMITTED_NOT_SAVED");
                if (result.LanguageRestartRequired)
                    message += "\n\n" + Localization.GetLocalizedString("CTRL_PREF_LANGUAGE_RESTART");
                MessageWindow.Show(this, message,
                    Title, MessageBoxButton.OK, result.Persisted ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                if (_closed)
                    return;
                var key = exception switch
                {
                    AdministrationException { Failure: AdministrationFailure.SourceChanged } => "CTRL_PREF_STALE",
                    ArgumentException or AdministrationException { Failure: AdministrationFailure.InvalidRequest } => "CTRL_PREF_INVALID",
                    _ => "CTRL_PREF_UNAVAILABLE"
                };
                MessageWindow.Show(this, Localization.GetLocalizedString(key), Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _saving = false;
                if (!_closed)
                    Save.IsEnabled = true;
            }
        }
    }
}
