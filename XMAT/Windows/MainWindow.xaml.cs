// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private const string XMATCaptureFileExtension = "xmatcap";
        private const string FiddlerFileExtension = "saz";
        private const string NetTraceFileExtension = "etl";
        private readonly string XMATFilter = $"{PublicUtilities.AppName} files (*.{XMATCaptureFileExtension})|*.{XMATCaptureFileExtension}";
        private readonly string FiddlerFilter = $"Fiddler SAZ files (*.{FiddlerFileExtension})|*.{FiddlerFileExtension}";
        private readonly string NetTraceFilter = $"Network trace files (*.{NetTraceFileExtension})|*.{NetTraceFileExtension}";
        private readonly AnalysisReportExportWorkflow
            _analysisReportExportWorkflow;

        private Cursor _originalCursor;
        private bool _isCloseInProgress;
        private bool _closeConfirmed;

        private ResourceDictionary _newLookResources;
        private ResourceDictionary _originalLookResources;

        public MainWindow()
        {
            CaptureAppSettings.Deserialize(CaptureAppModel.AppModel);

            // Apply the look and theme after preferences are deserialized
            SetLook(CaptureAppModel.AppModel.PreferencesModel.UseNewLook, CaptureAppModel.AppModel.PreferencesModel.Theme);
            // Comfort view sets the new look's spacing; the original look keeps its own.
            ComfortView.Apply(_newLookResources, CaptureAppModel.AppModel.PreferencesModel.ComfortView);

            _analysisReportExportWorkflow =
                new AnalysisReportExportWorkflow(
                    this,
                    new WpfAnalysisReportExportDialogService(),
                    ExportAnalysisReportAsync);

            InitializeComponent();
            NewLookToggle.Content = Localization.GetLocalizedString("NEW_LOOK_TOGGLE");
            NewLookToggle.ToolTip = Localization.GetLocalizedString("NEW_LOOK_TOOLTIP");
            NewLookToggle.IsChecked = LookState.Current.IsNewLook;
            System.Windows.Automation.AutomationProperties.SetName(
                AnalysisSplitter, Localization.GetLocalizedString("A11Y_SPLITTER_ANALYSIS"));
            SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
            Closed += (_, _) => SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
            // High contrast can turn on or off while the app runs, so the theme items are brought up to date as the
            // menu opens.
            EditMenu.SubmenuOpened += (_, _) => UpdateThemeMenu();

            // LOC
            FileMenu.Header = Localization.GetLocalizedString("FILE_MENU");
            EditMenu.Header = Localization.GetLocalizedString("EDIT_MENU");
            FileNewCapture.Header = Localization.GetLocalizedString("FILE_NEW_CAPTURE");
            FileLoadCaptures.Header = Localization.GetLocalizedString("FILE_LOAD_CAPTURES");
            FileSaveCaptures.Header = Localization.GetLocalizedString("FILE_SAVE_CAPTURES");
            FileImportCaptures.Header = Localization.GetLocalizedString("FILE_IMPORT_CAPTURES");
            FileExportCaptures.Header = Localization.GetLocalizedString("FILE_EXPORT_CAPTURES");
            FileExportSanitizedCaptures.Header = Localization.GetLocalizedString("FILE_EXPORT_SANITIZED");
            FileExportSanitizedCaptures.ToolTip = Localization.GetLocalizedString("SANITIZED_EXPORT_TOOLTIP");
            FileExit.Header = Localization.GetLocalizedString("FILE_EXIT");
            ViewClearCaptures.Header = Localization.GetLocalizedString("VIEW_CLEAR_CAPTURES");
            EditPreferences.Header = Localization.GetLocalizedString("EDIT_PREFERENCES");
            AnalysisMenu.Header = Localization.GetLocalizedString("ANALYSIS_MENU");
            ViewAnalyzeCaptures.Header = Localization.GetLocalizedString("VIEW_ANALYZE_CAPTURES");
            ViewAnalyzeCaptures.ToolTip = Localization.GetLocalizedString("ANALYZE_CAPTURE_REQUIRES_STOP_TOOLTIP");
            AnalysisExportReport.Header = Localization.GetLocalizedString("ANALYSIS_EXPORT_REPORT");
            AnalysisExportReport.ToolTip = Localization.GetLocalizedString("ANALYSIS_EXPORT_REPORT_TOOLTIP");
            HelpMenu.Header = Localization.GetLocalizedString("HELP_MENU");
            CollectLogs.Header = Localization.GetLocalizedString("COLLECT_LOGS");
            ViewGDKXInfo.Header = Localization.GetLocalizedString("GDKX_INFO");
            ActionsMenu.Header = Localization.GetLocalizedString("ACTIONS_MENU");
            ChangeProxyPort.Header = Localization.GetLocalizedString("PROXY_PORT_CHANGE");
            ChangeProxyPort.ToolTip = Localization.GetLocalizedString("PROXY_PORT_CHANGE_TOOLTIP");
            ExportRootCert.Header = Localization.GetLocalizedString("EXPORT_ROOT_CERT");
            ComposeRequest.Header = Localization.GetLocalizedString("COMPOSER_NEW_MENU");

            AppearanceMenu.Header = Localization.GetLocalizedString("EDIT_APPEARANCE");
            foreach (var item in ThemeMenuItems)
            {
                item.Header = Localization.GetLocalizedString("THEME_" + ((string)item.Tag).ToUpperInvariant());
            }
            ComfortViewMenu.Header = Localization.GetLocalizedString("COMFORT_VIEW");
            HighContrastThemeNote.Header = Localization.GetLocalizedString("THEME_HIGH_CONTRAST_NOTE");
            UpdateThemeMenu();
        }

        // Comfort view's tooltip in the new look, and in the original look, where the item is unavailable.
        public static string ComfortViewTooltip => Localization.GetLocalizedString("COMFORT_VIEW_TOOLTIP");

        public static string WhatsNewText => Localization.GetLocalizedString("WHATS_NEW_BUTTON");

        public static string ComfortViewNewLookOnlyTooltip =>
            Localization.GetLocalizedString("COMFORT_VIEW_NEW_LOOK_ONLY");

        // The Appearance menu's theme items, which name their theme in Tag.
        private IEnumerable<MenuItem> ThemeMenuItems =>
            AppearanceMenu.Items.OfType<MenuItem>().Where(item => item.Tag is string);


        // Follows the switch's state, so a click, the keyboard and accessibility tools all change the look.
        private void NewLookToggle_Changed(object sender, RoutedEventArgs e)
        {
            bool newLook = NewLookToggle.IsChecked == true;
            if (newLook == LookState.Current.IsNewLook)
            {
                return;
            }
            SetLook(newLook, ThemeManager.CurrentTheme);
            UpdateThemeMenu();
            CaptureAppModel.AppModel.PreferencesModel.UseNewLook = newLook;
            CaptureAppSettings.Serialize(CaptureAppModel.AppModel);
        }

        // Shows the redesigned resources (Looks/NewLook.xaml, which App.xaml merges) or the original ones, so the two
        // can be compared. Views take the layout values that differ from LookState, so open captures keep their data,
        // selection and filters.
        private void SetLook(bool newLook, string theme)
        {
            var app = Application.Current;
            _newLookResources ??= app.Resources;
            var resources = newLook
                ? _newLookResources
                : _originalLookResources ??= ThemeManager.CreateLook(newLook: false);
            LookState.Current.IsNewLook = newLook;
            // The look's resources get the theme before they are shown, in one swap: views that resolved resources
            // against one theme can miss a later theme change, and would show a mix of the two.
            ThemeManager.PrepareTheme(resources, theme, newLook);
            TextScale.Apply(resources, TextScale.ReadFactor());
            if (!ReferenceEquals(app.Resources, resources))
            {
                app.Resources = resources;
            }
            ThemeManager.RaiseThemeChanged();
        }

        // The Windows Text size setting can change while XMAT runs.
        private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
            Dispatcher.BeginInvoke(new Action(() => TextScale.Apply(Application.Current.Resources, TextScale.ReadFactor())));

        private void ChangeProxyPort_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = CaptureConnectionView.CanChangeProxyPort(CaptureAppModel.AppModel.SelectedDeviceContext);
        }

        private async void ChangeProxyPort_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (CaptureConnectionView.TryGetCaptureContext(
                CaptureAppModel.AppModel.SelectedDeviceContext, out var context, out var controller))
            {
                await CaptureConnectionView.ShowPortChangeAsync(context, controller);
            }
        }

        // One non-modal manager for the application's session host lists, brought back if open.
        private void ManageHostLists_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            HostListManagerWindow.ShowOrActivate(this, CaptureAppModel.AppModel.HostListPolicy);
        }

        // Each new request gets its own non-modal composer, like Edit and resend; its sends are recorded in the Replays tab.
        private void ComposeRequest_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            RequestComposerWindow.OpenForApplication(this);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            _originalCursor = Cursor;

            DataContext = CaptureAppModel.AppModel;

            // if we have tabs, select the first one
            if (CaptureAppModel.AppModel.CaptureDeviceContexts.Any())
                CaptureAppModel.AppModel.SelectedDeviceContext = CaptureAppModel.AppModel.CaptureDeviceContexts.Last();

            // hook into the blocking operation event system
            PublicUtilities.BlockingOperationStarted +=
                (object sender, EventArgs args) =>
                {
                    Cursor = Cursors.Wait;
                };
            PublicUtilities.BlockingOperationEnded +=
                (object sender, EventArgs args) =>
                {
                    Cursor = _originalCursor;
                };
        }

        // What's new opens by itself once for each edition, once the window first shows.
        private void Window_ContentRendered(object sender, EventArgs e)
        {
            if (WhatsNewWindow.OpensAtStartup(CaptureAppModel.AppModel.PreferencesModel))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(OpenWhatsNewWhenActive));
            }
        }

        // What's new waits until this window is active, so it opens after any prompt startup shows, such as proxy
        // recovery's, and not while someone works in another app. It counts as seen once it opens.
        private void OpenWhatsNewWhenActive()
        {
            if (!IsVisible)
            {
                return;
            }

            if (!IsActive)
            {
                void OnActivated(object sender, EventArgs e)
                {
                    Activated -= OnActivated;
                    Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(OpenWhatsNewWhenActive));
                }

                Activated += OnActivated;
                return;
            }

            CaptureAppModel.AppModel.PreferencesModel.WhatsNewSeen = WhatsNewWindow.Edition;
            CaptureAppSettings.Serialize(CaptureAppModel.AppModel);
            new WhatsNewWindow { Owner = this }.ShowDialog();
        }

        private async void Window_Closing(object sender, CancelEventArgs e)
        {
            if (_closeConfirmed)
            {
                return;
            }

            e.Cancel = true;
            if (_isCloseInProgress)
            {
                return;
            }

            if (!await _analysisReportExportWorkflow.RequestCloseAsync())
            {
                return;
            }

            _isCloseInProgress = true;
            var wasEnabled = IsEnabled;
            IsEnabled = false;

            try
            {
                // Let WPF finish the synchronous Closing event before showing dialogs or closing again.
                await Task.Yield();

                if (!await CaptureAppModel.AppModel.CanCloseAsync())
                {
                    if (CaptureAppModel.AppModel.IsCaptureDataOperationRunning)
                    {
                        MessageWindow.Show(
                            Localization.GetLocalizedString("CAPTURE_DATA_BUSY_CLOSE"),
                            Localization.GetLocalizedString("FILE_EXIT"),
                            MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    return;
                }

                if (!CaptureAppSettings.Serialize(CaptureAppModel.AppModel))
                {
                    return;
                }
                _closeConfirmed = true;
                Close();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                _closeConfirmed = false;
                PublicUtilities.AppLog(LogLevel.ERROR, $"Failed to close the application: {ex}");
                MessageWindow.Show(
                    Localization.GetLocalizedString("CAPTURE_CLOSE_ERROR_MESSAGE", ex.Message),
                    Localization.GetLocalizedString("CAPTURE_CLOSE_ERROR_TITLE"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                if (!_closeConfirmed)
                {
                    _analysisReportExportWorkflow.CancelClosing();
                    CaptureAppModel.AppModel.CancelClosePreparation();
                }
                _isCloseInProgress = false;
                IsEnabled = wasEnabled;
            }
        }

        private async void AllCaptureDevicesPanel_TabClosed(object sender, RoutedEventArgs e)
        {
            var args = (e as TabClosedRoutedEventArgs);
            if (args?.CaptureDeviceContext == null)
            {
                return;
            }

            await HandleCloseDeviceTabAsync(args.CaptureDeviceContext);
        }

        private async Task HandleCloseDeviceTabAsync(ICaptureDeviceContext captureDevice)
        {
            if (captureDevice?.CaptureController == null ||
                !CaptureAppModel.AppModel.TryBeginCaptureDataOperation(out var operationLease))
            {
                return;
            }

            using (operationLease)
            {
                try
                {
                    if (!await captureDevice.CaptureController.CanCloseAsync())
                    {
                        return;
                    }

                    await CaptureAppModel.AppModel.RemoveDeviceContextAsync(captureDevice);
                    CaptureAppSettings.Serialize(CaptureAppModel.AppModel);
                }
                catch (Exception ex)
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Failed to close capture '{captureDevice.DeviceName}': {ex}");
                    MessageWindow.Show(
                        Localization.GetLocalizedString("CAPTURE_CLOSE_ERROR_MESSAGE", ex.Message),
                        Localization.GetLocalizedString("CAPTURE_CLOSE_ERROR_TITLE"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
        }

        private void CaptureErrorsPanel_TabAdded(object sender, RoutedEventArgs e)
        {
            // is there anything that needs doing here?
        }

        private void CaptureErrorsPanel_TabClosed(object sender, RoutedEventArgs e)
        {
            var args = e as AnalysisTabClosedRoutedEventArgs;
            CaptureAppModel.AppModel.RemoveAnalysisRun(args.AnalysisRun);
        }

        private void New_Executed(object sender, RoutedEventArgs e)
        {
            if (!CaptureAppModel.AppModel.CanModifyCaptureData)
            {
                return;
            }

            // New Capture: the new look's cards, or the original look's dialog.
            Window dialog = LookState.Current.IsNewLook ? new NewCaptureWindow() : new AddDeviceWindow();
            dialog.Owner = Application.Current.MainWindow;
            var confirmed = dialog.ShowDialog();
            var deviceSelector = (INewCaptureDialog)dialog;

            if (confirmed ?? false)
            {
                var context = CaptureAppModel.AppModel.GetDeviceContext(deviceSelector.SelectedDeviceType, deviceSelector.SelectedDeviceName, deviceSelector.SelectedCaptureType, false);
                if (context != null)
                {
                    CaptureAppModel.AppModel.SelectedDeviceContext = context;
                    MessageWindow.Show(Localization.GetLocalizedString("DEVICE_CAPTURE_ALREADY_EXISTS_MESSAGE"), Localization.GetLocalizedString("DEVICE_CAPTURE_ALREADY_EXISTS_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                else
                {
                    context = CaptureAppModel.AppModel.AddDeviceContext(
                        deviceSelector.SelectedDeviceType,
                        deviceSelector.SelectedDeviceName,
                        deviceSelector.SelectedCaptureType,
                        false,
                        null);
                    CaptureAppModel.AppModel.SelectedDeviceContext = context;
                    CaptureAppSettings.Serialize(CaptureAppModel.AppModel);
                }
            }
            else
            {
                if (deviceSelector.Result == AddDeviceWindow.AddDeviceResult.Failed_NoDefaultConsole)
                {
                    MessageWindow.Show(Localization.GetLocalizedString("NO_DEFAULT_CONSOLE_MESSAGE"), Localization.GetLocalizedString("NO_DEFAULT_CONSOLE_TITLE"), MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                else if (deviceSelector.Result == AddDeviceWindow.AddDeviceResult.Failed_NeedGDKX)
                {
                    // Show our message box here
                    GDKXHelper.IsGDKXInstalled(true);
                    return;
                }
            }
        }

        private void Open_Executed(object sender, RoutedEventArgs e)
        {
            if (!CaptureAppModel.AppModel.CanModifyCaptureData)
            {
                return;
            }

            string filename = string.Empty;
            if (e is ExecutedRoutedEventArgs args)
                filename = args.Parameter as string;

            if (string.IsNullOrEmpty(filename))
            {
                var openFileDialog = new OpenFileDialog
                {
                    Filter = XMATFilter
                };

                if (openFileDialog.ShowDialog() == true)
                {
                    filename = openFileDialog.FileName;
                }
            }

            if (!string.IsNullOrEmpty(filename))
            {
                try
                {
                    CaptureLoadResult load =
                        CaptureAppModel.AppModel.LoadDataCaptures(
                        filename);
                    if (CaptureAppModel.AppModel
                        .CaptureDeviceContexts.Any())
                    {
                        CaptureAppModel.AppModel
                            .SelectedDeviceContext =
                            CaptureAppModel.AppModel
                                .CaptureDeviceContexts.Last();
                    }
                    string warning =
                        CaptureOpenWarningKey(
                            load);
                    if (warning != null)
                    {
                        MessageWindow.Show(
                            Localization.GetLocalizedString(
                                warning),
                            Localization.GetLocalizedString(
                                "CAPTURE_TEXT_AMBIGUOUS_TITLE"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                }
                catch (SqLtSchemaException ex)
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Capture open rejected ({ex.Failure}).");
                    MessageWindow.Show(
                        Localization.GetLocalizedString(
                            CaptureOpenErrorKey(ex.Failure)),
                        Localization.GetLocalizedString(
                            "CAPTURE_OPEN_ERROR_TITLE"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                catch (Exception ex) when (
                    !ExceptionUtilities.IsFatal(ex))
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Capture open failed ({ex.GetType().FullName}).");
                    MessageWindow.Show(
                        Localization.GetLocalizedString(
                            "CAPTURE_OPEN_ERROR"),
                        Localization.GetLocalizedString(
                            "CAPTURE_OPEN_ERROR_TITLE"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
        }

        internal static string CaptureOpenErrorKey(
            SqLtSchemaFailure failure) =>
            failure switch
            {
                SqLtSchemaFailure.Limit =>
                    "CAPTURE_OPEN_SCHEMA_LIMIT",
                SqLtSchemaFailure.Sidecar =>
                    "CAPTURE_OPEN_SIDECAR",
                SqLtSchemaFailure.UnsupportedLocation =>
                    "CAPTURE_OPEN_LOCATION",
                SqLtSchemaFailure.UnsupportedVersion =>
                    "CAPTURE_OPEN_FUTURE_VERSION",
                _ => "CAPTURE_OPEN_SCHEMA_ERROR",
            };

        internal static string CaptureOpenWarningKey(
            CaptureLoadResult result) =>
            result?.AddedOrReplaced == true &&
            result.Source?.Semantics ==
                CaptureTextSemantics.AmbiguousUnmarked
                ? "CAPTURE_TEXT_AMBIGUOUS_WARNING"
                : null;

        private void Save_Executed(object sender, RoutedEventArgs e)
        {
            if (!CaptureAppModel.AppModel.CanModifyCaptureData)
            {
                return;
            }

            var saveFileDialog = new SaveFileDialog
            {
                Filter = XMATFilter
            };

            if (saveFileDialog.ShowDialog() == true && !string.IsNullOrEmpty(saveFileDialog.FileName))
            {
                try
                {
                    if (!CaptureAppModel.AppModel.TrySaveDataCaptures(
                        saveFileDialog.FileName))
                    {
                        MessageWindow.Show(
                            Localization.GetLocalizedString(
                                "CAPTURE_SAVE_ERROR_BUSY"),
                            Localization.GetLocalizedString(
                                "CAPTURE_SAVE_ERROR_TITLE"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                }
                catch (CaptureSaveException ex)
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Capture save failed ({ex.Failure}).");
                    MessageWindow.Show(
                        Localization.GetLocalizedString(
                            CaptureSaveFailureMessageKey(
                                ex.Failure)),
                        Localization.GetLocalizedString(
                            "CAPTURE_SAVE_ERROR_TITLE"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
        }

        internal static string CaptureSaveFailureMessageKey(
            CaptureSaveFailure failure) =>
            failure switch
            {
                CaptureSaveFailure.Refused =>
                    "CAPTURE_SAVE_ERROR_REFUSED",
                CaptureSaveFailure.DestinationLocked =>
                    "CAPTURE_SAVE_ERROR_LOCKED",
                _ =>
                    "CAPTURE_SAVE_ERROR_FAILED",
            };

        private async void Import_Executed(object sender, RoutedEventArgs e)
        {
            if (!CaptureAppModel.AppModel.CanBeginCaptureDataOperation)
            {
                return;
            }

            string filename = string.Empty;
            if (e is ExecutedRoutedEventArgs args)
                filename = args.Parameter as string;

            if (string.IsNullOrEmpty(filename))
            {
                var openFileDialog = new OpenFileDialog
                {
                    Filter = $"{FiddlerFilter}|{NetTraceFilter}"
                };

                if (openFileDialog.ShowDialog() == true)
                {
                    filename = openFileDialog.FileName;
                }
            }

            if (!string.IsNullOrEmpty(filename))
            {
                if (!CaptureAppModel.AppModel.TryBeginCaptureDataOperation(
                    out var operationLease,
                    requireAllCapturesStopped: true))
                {
                    return;
                }

                using (operationLease)
                {
                    var importType = filename.EndsWith(
                        $".{NetTraceFileExtension}",
                        StringComparison.OrdinalIgnoreCase)
                        ? ImportType.NetTrace
                        : ImportType.Fiddler;

                    try
                    {
                        await CaptureAppModel.AppModel.ImportDataCapturesAsync(importType, filename);
                    }
                    catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                    {
                        PublicUtilities.AppLog(LogLevel.ERROR, $"Capture import failed: {ex}");
                        MessageWindow.Show(
                            Localization.GetLocalizedString("WEBCAP_IMPORT_ERROR", ex.Message),
                            Localization.GetLocalizedString("WEBCAP_IMPORT_ERROR_TITLE"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                }
            }
        }

        private void Exit_Executed(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Preferences_Executed(object sender, RoutedEventArgs e)
        {
            var pw = new PreferencesWindow
            {
                Owner = this,
                DataContext = CaptureAppModel.AppModel.PreferencesModel
            };
            pw.ShowDialog();
        }

        private void CollectLogs_Executed(object sender, RoutedEventArgs e)
        {
            string strOutZipName = PublicUtilities.CollectLogs();
            MessageWindow.Show(Localization.GetLocalizedString("LOGS_COLLECTED_MESSAGE", strOutZipName), Localization.GetLocalizedString("LOGS_COLLECTED_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ViewGDKXInfo_Executed(object sender, RoutedEventArgs e)
        {
            string strGDKXPath = GDKXHelper.GetGDKXPath(out string gdkxVersion);

            if (String.IsNullOrEmpty(strGDKXPath) || String.IsNullOrEmpty(gdkxVersion))
            {
                MessageWindow.Show(Localization.GetLocalizedString("GDKX_NOT_FOUND"), Localization.GetLocalizedString("GDKX_DETAILS_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageWindow.Show(Localization.GetLocalizedString("GDKX_DETAILS", gdkxVersion, strGDKXPath), Localization.GetLocalizedString("GDKX_DETAILS_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void ClearAllCaptures_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = CaptureAppModel.AppModel.SelectedDeviceContext != null &&
                          !CaptureAppModel.AppModel.SelectedDeviceContext.IsReadOnly &&
                          CaptureAppModel.AppModel.CanModifyCaptureData;
        }

        private void ClearAllCaptures_Executed(object sender, RoutedEventArgs e)
        {
            if (!CaptureAppModel.AppModel.CanModifyCaptureData)
            {
                return;
            }

            if (!CaptureAppModel.AppModel.TryClearAllCaptures(
                CaptureAppModel.AppModel.SelectedDeviceContext.CaptureController))
            {
                MessageWindow.Show(
                    Localization.GetLocalizedString("PROXY_OPERATION_BUSY"),
                    Localization.GetLocalizedString("VIEW_CLEAR_CAPTURES"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }

        private void AnalyzeCaptures_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = CaptureAppModel.AppModel.CanAnalyzeCaptures;
        }

        private void CaptureDataCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = CaptureAppModel.AppModel.CanModifyCaptureData;
        }

        private void Import_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = CaptureAppModel.AppModel.CanBeginCaptureDataOperation;
        }

        private async void AnalyzeCaptures_Executed(object sender, RoutedEventArgs e)
        {
            if (!CaptureAppModel.AppModel.CanAnalyzeCaptures)
            {
                return;
            }

            var captureDeviceContext = CaptureAppModel.AppModel.SelectedDeviceContext;
            var list = from ca in CaptureAppModel.AppModel.CaptureAnalyzers
                       where ca.SupportedCaptureMethod == captureDeviceContext.CaptureController.CaptureMethod
                       select ca;

            if (list.Any())
            {
                list.First().IsSelected = true;
            }

            var selectorWindow = new CaptureAnalyzerWindow(
                (captureDeviceContext.CaptureController as WebServiceDeviceCaptureController)?.ProcessFilter ??
                    ProcessFilterSpec.Empty)
            {
                Owner = this,
                DataContext = list
            };

            // show the list of available analyzers
            var confirmed = selectorWindow.ShowDialog();

            if (confirmed ?? false)
            {
                ICaptureAnalyzer selected = list.Where(x => x.IsSelected).First();

                if (!CaptureAppModel.AppModel.TryBeginAnalysis(out var analysisLease))
                {
                    return;
                }

                using (analysisLease)
                {
                    var analysisRun = CaptureAppModel.AppModel.AddAnalysisRun(
                        selected,
                        selectorWindow.ProcessFilterForRun);
                    CaptureErrorsPanel.AddedAnalysis(analysisRun);
                    await HandleAnalyzerChosen(
                        analysisRun,
                        captureDeviceContext.CaptureController);
                }
            }
        }

        private async Task HandleAnalyzerChosen(
            AnalysisRunModel analysisRun,
            IDeviceCaptureController captureController)
        {
            ECaptureAnalyzerResult analyzerResult = await CaptureAppModel.AppModel.RunAnalysisAsync(
                analysisRun, captureController);

            void OnError(string strErrorMsg)
            {
                MessageWindow.Show(
                    strErrorMsg,
                    Localization.GetLocalizedString("WEBCAP_ANALYSIS_ERROR_TITLE"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            switch (analyzerResult)
            {
                case ECaptureAnalyzerResult.Success:
                {
                    break;
                }

                case ECaptureAnalyzerResult.NoSuitableData:
                {
                    OnError(Localization.GetLocalizedString("WEBCAP_ANALYSIS_ERROR_NOSUITABLE"));
                    break;
                }

                case ECaptureAnalyzerResult.WorkLimit:
                {
                    OnError(Localization.GetLocalizedString(
                        "WEBCAP_ANALYSIS_ERROR_WORK_LIMIT"));
                    break;
                }

                case ECaptureAnalyzerResult.UnknownError:
                {
                    OnError(Localization.GetLocalizedString("WEBCAP_ANALYSIS_ERROR_UNKNOWN"));
                    break;
                }
            }
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (!CaptureAppModel.AppModel.CanModifyCaptureData)
            {
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files.Any())
                {
                    foreach (string file in files)
                    {
                        if (file.EndsWith($".{FiddlerFileExtension}", StringComparison.OrdinalIgnoreCase) ||
                            file.EndsWith($".{NetTraceFileExtension}", StringComparison.OrdinalIgnoreCase))
                            AppCommands.Import.Execute(file, this);
                        else if (file.EndsWith($".{XMATCaptureFileExtension}"))
                            ApplicationCommands.Open.Execute(file, this);
                    }
                }
            }
        }
        private void ExportRootCert_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            XMAT.WebServiceCapture.Proxy.WebServiceProxy.CertManager.ExportRootCertificate(PublicUtilities.DesktopDirectoryPath);
        }

        private void UpdateThemeMenu()
        {
            foreach (var item in ThemeMenuItems)
            {
                item.IsChecked = (string)item.Tag == ThemeManager.CurrentTheme;
            }
            ToggleDarkMode.IsChecked = ThemeManager.CurrentTheme == "Dark";
            ComfortViewMenu.IsChecked = CaptureAppModel.AppModel.PreferencesModel.ComfortView;
            HighContrastThemeNote.Visibility = SystemParameters.HighContrast ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SelectTheme_Click(object sender, RoutedEventArgs e)
        {
            var item = (MenuItem)sender;
            // The original look's Dark Mode item switches between its two themes.
            string theme = item == ToggleDarkMode ? (item.IsChecked ? "Dark" : "Light") : (string)item.Tag;
            ThemeManager.ApplyTheme(theme);
            CaptureAppModel.AppModel.PreferencesModel.Theme = theme;
            UpdateThemeMenu();
            CaptureAppSettings.Serialize(CaptureAppModel.AppModel);
        }

        private void WhatsNew_Click(object sender, RoutedEventArgs e) => new WhatsNewWindow { Owner = this }.ShowDialog();

        // The item is checkable, so its check mark already shows the new setting. The new look's views follow at once.
        private void ComfortView_Click(object sender, RoutedEventArgs e)
        {
            bool comfortView = ComfortViewMenu.IsChecked;
            ComfortView.Apply(_newLookResources, comfortView);
            CaptureAppModel.AppModel.PreferencesModel.ComfortView = comfortView;
            CaptureAppSettings.Serialize(CaptureAppModel.AppModel);
        }

        private void ExportAnalysisReport_CanExecute(
            object sender,
            CanExecuteRoutedEventArgs e)
        {
            e.CanExecute =
                !_analysisReportExportWorkflow.IsRunning &&
                !_analysisReportExportWorkflow.ClosingStarted &&
                AnalysisReportExportCommand.CanExecute(
                    CaptureAppModel.AppModel.AnalysisRuns);
        }

        private async void ExportAnalysisReport_Executed(
            object sender,
            ExecutedRoutedEventArgs e)
        {
            try
            {
                AnalysisExportSource source =
                    AnalysisReportExportCommand.SnapshotSelected(
                    CaptureAppModel.AppModel.AnalysisRuns);
                if (source == null ||
                    _analysisReportExportWorkflow.ClosingStarted)
                {
                    return;
                }

                await _analysisReportExportWorkflow.RunAsync(
                    source);
            }
            catch (Exception exception) when (
                !ExceptionUtilities.IsFatal(exception))
            {
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Analysis report export workflow failed: {exception}");
            }
        }

        private async Task<string> ExportAnalysisReportAsync(
            AnalysisExportSource source,
            string destinationParent)
        {
            using (PublicUtilities.BlockingOperation())
            {
                return await Task.Run(() =>
                    new AnalysisReportExporter().Export(
                        source,
                        destinationParent));
            }
        }
    }
}
