// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.Telemetry;
using XMAT.WebServiceCapture;

namespace XMAT
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
#if XMAT_PRODUCT_TELEMETRY
        internal static readonly RoutedUICommand TelemetryPreferenceCommand =
            new("Product Telemetry", "TelemetryPreference", typeof(MainWindow));
#endif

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

        public MainWindow()
        {
            CaptureAppSettings.Deserialize(CaptureAppModel.AppModel);

            // Apply theme after preferences are deserialized
            ThemeManager.ApplyTheme(CaptureAppModel.AppModel.PreferencesModel.Theme);

            _analysisReportExportWorkflow =
                new AnalysisReportExportWorkflow(
                    this,
                    new WpfAnalysisReportExportDialogService(),
                    ExportAnalysisReportAsync);

            InitializeComponent();

            // LOC
            FileMenu.Header = Localization.GetLocalizedString("FILE_MENU");
            EditMenu.Header = Localization.GetLocalizedString("EDIT_MENU");
#if XMAT_PRODUCT_TELEMETRY
            AddTelemetryMenu(MainMenuBar, TelemetryPreference_Executed);
#endif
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

            // Sync dark mode checkbox with saved preference
            ToggleDarkMode.IsChecked = CaptureAppModel.AppModel.PreferencesModel.Theme == "Dark";
        }

        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal static void AddTelemetryMenu(Menu menu, ExecutedRoutedEventHandler executed)
        {
#if XMAT_PRODUCT_TELEMETRY
            var preference = new MenuItem
            {
                Name = "TelemetryPreference",
                Header = Localization.GetLocalizedString("TELEMETRY_PREFERENCE"),
                Command = TelemetryPreferenceCommand
            };
            var options = new MenuItem
            {
                Name = "OptionsMenu",
                Header = Localization.GetLocalizedString("OPTIONS_MENU")
            };
            options.Items.Add(preference);
            BindTelemetryPreference(menu, executed);
            menu.Items.Insert(2, options);
#endif
        }

#if XMAT_PRODUCT_TELEMETRY
        private static void BindTelemetryPreference(Menu menu, ExecutedRoutedEventHandler executed)
        {
            menu.CommandBindings.Add(new CommandBinding(TelemetryPreferenceCommand, executed));
        }
#endif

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
#if XMAT_PRODUCT_TELEMETRY
            if (!XmatTelemetryService.Consent.PromptIfMissing(AskTelemetryConsent))
            {
                ShowConsentSaveFailure();
            }
            XmatTelemetryService.Current.Ready();
            XmatTelemetryService.Current.Use(CaptureAppModel.AppModel.PreferencesModel.Theme == "Dark"
                ? TelemetryFeature.DarkTheme : TelemetryFeature.LightTheme);
            if (CaptureAppModel.AppModel.PreferencesModel.Language == "en-us")
            {
                XmatTelemetryService.Current.Use(TelemetryFeature.EnglishLanguage);
            }
#endif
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

#if XMAT_PRODUCT_TELEMETRY
        private void TelemetryPreference_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!XmatTelemetryService.Consent.Apply(AskTelemetryConsent()))
            {
                ShowConsentSaveFailure();
            }
        }

        private bool? AskTelemetryConsent()
        {
            var message = Localization.GetLocalizedString(
                XmatTelemetryService.Consent.State == TelemetryConsentState.Accepted
                    ? "TELEMETRY_CONSENT_ACCEPTED" : "TELEMETRY_CONSENT_NOT_ACCEPTED");
            var result = MessageBox.Show(this, message + "\n\n" +
                Localization.GetLocalizedString("TELEMETRY_CONSENT_MESSAGE"),
                Localization.GetLocalizedString("TELEMETRY_PREFERENCE"),
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            return result switch
            {
                MessageBoxResult.Yes => true,
                MessageBoxResult.No => false,
                _ => null
            };
        }

        private void ShowConsentSaveFailure() => MessageBox.Show(this,
            Localization.GetLocalizedString("TELEMETRY_CONSENT_SAVE_FAILED"),
            Localization.GetLocalizedString("TELEMETRY_PREFERENCE"),
            MessageBoxButton.OK, MessageBoxImage.Warning);
#endif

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
                        MessageBox.Show(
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
                MessageBox.Show(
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
                    MessageBox.Show(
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

            using var operation = XmatTelemetryService.Current.Begin(TelemetryOperationKind.DeviceAdd);
            AddDeviceWindow deviceSelector = new()
            {
                Owner = Application.Current.MainWindow
            };
            var confirmed = deviceSelector.ShowDialog();

            if (confirmed ?? false)
            {
                var context = CaptureAppModel.AppModel.GetDeviceContext(deviceSelector.SelectedDeviceType, deviceSelector.SelectedDeviceName, deviceSelector.SelectedCaptureType, false);
                if (context != null)
                {
                    operation.Complete(TelemetryOutcome.Failed, TelemetryError.AlreadyExists);
                    CaptureAppModel.AppModel.SelectedDeviceContext = context;
                    MessageBox.Show(Localization.GetLocalizedString("DEVICE_CAPTURE_ALREADY_EXISTS_MESSAGE"), Localization.GetLocalizedString("DEVICE_CAPTURE_ALREADY_EXISTS_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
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
                    operation.Complete(context: XmatTelemetryService.ContextFor(context));
                }
            }
            else
            {
                if (deviceSelector.Result == AddDeviceWindow.AddDeviceResult.Failed_NoDefaultConsole)
                {
                    operation.Complete(TelemetryOutcome.Failed, TelemetryError.MissingDefaultConsole);
                    MessageBox.Show(Localization.GetLocalizedString("NO_DEFAULT_CONSOLE_MESSAGE"), Localization.GetLocalizedString("NO_DEFAULT_CONSOLE_TITLE"), MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                else if (deviceSelector.Result == AddDeviceWindow.AddDeviceResult.Failed_NeedGDKX)
                {
                    operation.Complete(TelemetryOutcome.Failed, TelemetryError.MissingGdk);
                    // Show our message box here
                    GDKXHelper.IsGDKXInstalled(true);
                    return;
                }
                operation.Complete(TelemetryOutcome.Cancelled);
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
            var entryPoint = string.IsNullOrEmpty(filename) ? TelemetryEntryPoint.Menu : TelemetryEntryPoint.DragDrop;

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
                    CaptureLoadResult load = null;
                    ExecuteFileOperation(TelemetryOperationKind.LoadCaptures, filename,
                        () => load = CaptureAppModel.AppModel.LoadDataCaptures(filename), entryPoint);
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
                        MessageBox.Show(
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
                    MessageBox.Show(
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
                    MessageBox.Show(
                        Localization.GetLocalizedString(
                            "CAPTURE_OPEN_ERROR"),
                        Localization.GetLocalizedString(
                            "CAPTURE_OPEN_ERROR_TITLE"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
            else
            {
                FileDialogCancelled(TelemetryOperationKind.LoadCaptures);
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
                using var operation = XmatTelemetryService.Current.Begin(
                    TelemetryOperationKind.SaveCaptures, TelemetryFeature.CaptureFiles,
                    entryPoint: TelemetryEntryPoint.Menu);
                try
                {
                    if (!CaptureAppModel.AppModel.TrySaveDataCaptures(
                        saveFileDialog.FileName))
                    {
                        operation.Complete(TelemetryOutcome.Cancelled);
                        MessageBox.Show(
                            Localization.GetLocalizedString(
                                "CAPTURE_SAVE_ERROR_BUSY"),
                            Localization.GetLocalizedString(
                                "CAPTURE_SAVE_ERROR_TITLE"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                    else
                    {
                        operation.Complete(fileSize: FileSizeForTelemetry(saveFileDialog.FileName));
                    }
                }
                catch (CaptureSaveException ex)
                {
                    operation.Fail(ex);
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Capture save failed ({ex.Failure}).");
                    MessageBox.Show(
                        Localization.GetLocalizedString(
                            CaptureSaveFailureMessageKey(
                                ex.Failure)),
                        Localization.GetLocalizedString(
                            "CAPTURE_SAVE_ERROR_TITLE"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
            else
            {
                FileDialogCancelled(TelemetryOperationKind.SaveCaptures);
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
            var entryPoint = string.IsNullOrEmpty(filename) ? TelemetryEntryPoint.Menu : TelemetryEntryPoint.DragDrop;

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
                        if (importType == ImportType.Fiddler)
                        {
                            await ExecuteFileOperationAsync(TelemetryOperationKind.ImportSaz, filename,
                                () => CaptureAppModel.AppModel.ImportDataCapturesAsync(importType, filename), entryPoint);
                        }
                        else
                        {
                            await CaptureAppModel.AppModel.ImportDataCapturesAsync(importType, filename);
                        }
                    }
                    catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                    {
                        PublicUtilities.AppLog(LogLevel.ERROR, $"Capture import failed: {ex}");
                        MessageBox.Show(
                            Localization.GetLocalizedString("WEBCAP_IMPORT_ERROR", ex.Message),
                            Localization.GetLocalizedString("WEBCAP_IMPORT_ERROR_TITLE"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                }
            }
            else
            {
                FileDialogCancelled(TelemetryOperationKind.ImportSaz);
            }
        }

        private void Exit_Executed(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Preferences_Executed(object sender, RoutedEventArgs e)
        {
            XmatTelemetryService.Current.Use(TelemetryFeature.Preferences);
            var pw = new PreferencesWindow
            {
                Owner = this,
                DataContext = CaptureAppModel.AppModel.PreferencesModel
            };
            pw.ShowDialog();
        }

        private void CollectLogs_Executed(object sender, RoutedEventArgs e)
        {
            using var operation = XmatTelemetryService.Current.Begin(TelemetryOperationKind.CollectLogs, TelemetryFeature.DebugLogs);
            string strOutZipName = PublicUtilities.CollectLogs();
            operation.Complete();
            MessageBox.Show(Localization.GetLocalizedString("LOGS_COLLECTED_MESSAGE", strOutZipName), Localization.GetLocalizedString("LOGS_COLLECTED_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ViewGDKXInfo_Executed(object sender, RoutedEventArgs e)
        {
            XmatTelemetryService.Current.Use(TelemetryFeature.GdkInfo);
            string strGDKXPath = GDKXHelper.GetGDKXPath(out string gdkxVersion);

            if (String.IsNullOrEmpty(strGDKXPath) || String.IsNullOrEmpty(gdkxVersion))
            {
                XmatTelemetryService.Current.Track(new(TelemetryEventKind.Counter, TelemetryFeature.GdkInfo,
                    Outcome: TelemetryOutcome.Failed, Error: TelemetryError.MissingGdk, Count: 1));
                MessageBox.Show(Localization.GetLocalizedString("GDKX_NOT_FOUND"), Localization.GetLocalizedString("GDKX_DETAILS_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(Localization.GetLocalizedString("GDKX_DETAILS", gdkxVersion, strGDKXPath), Localization.GetLocalizedString("GDKX_DETAILS_TITLE"), MessageBoxButton.OK, MessageBoxImage.Information);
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
                MessageBox.Show(
                    Localization.GetLocalizedString("PROXY_OPERATION_BUSY"),
                    Localization.GetLocalizedString("VIEW_CLEAR_CAPTURES"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                XmatTelemetryService.Current.Use(TelemetryFeature.ClearCaptures);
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
                MessageBox.Show(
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
            using var operation = XmatTelemetryService.Current.Begin(TelemetryOperationKind.ExportRootCertificate, TelemetryFeature.RootCertificate);
            XMAT.WebServiceCapture.Proxy.WebServiceProxy.CertManager.ExportRootCertificate(PublicUtilities.DesktopDirectoryPath);
            operation.Complete();
        }

        private void ToggleDarkMode_Click(object sender, RoutedEventArgs e)
        {
            string theme = ToggleDarkMode.IsChecked ? "Dark" : "Light";
            ThemeManager.ApplyTheme(theme);
            CaptureAppModel.AppModel.PreferencesModel.Theme = theme;
            CaptureAppSettings.Serialize(CaptureAppModel.AppModel);
            XmatTelemetryService.Current.Use(ToggleDarkMode.IsChecked ? TelemetryFeature.DarkTheme : TelemetryFeature.LightTheme);
        }

        private static void ExecuteFileOperation(TelemetryOperationKind kind, string path, Action action,
            TelemetryEntryPoint entryPoint = TelemetryEntryPoint.Menu, bool supported = true)
        {
            using var operation = XmatTelemetryService.Current.Begin(kind, TelemetryFeature.CaptureFiles, entryPoint: entryPoint);
            if (!supported)
            {
                Trace.TraceWarning("XMAT capture export does not support this capture method.");
                operation.Complete(TelemetryOutcome.Unsupported);
                return;
            }
            try
            {
                action();
                operation.Complete(fileSize: FileSizeForTelemetry(path));
            }
            catch (Exception ex)
            {
                operation.Fail(ex);
                throw;
            }
        }

        private static async Task ExecuteFileOperationAsync(TelemetryOperationKind kind, string path,
            Func<Task<TelemetryOutcome>> action, TelemetryEntryPoint entryPoint)
        {
            using var operation = XmatTelemetryService.Current.Begin(kind, TelemetryFeature.CaptureFiles,
                new(CaptureType.WebProxy, DeviceType.Unknown, CaptureOrigin.Imported), entryPoint);
            try
            {
                var outcome = await action();
                operation.Complete(outcome, fileSize: FileSizeForTelemetry(path));
            }
            catch (Exception ex)
            {
                operation.Fail(ex);
                throw;
            }
        }

        private static long FileSizeForTelemetry(string path)
        {
            if (!XmatTelemetryService.Current.IsEnabled)
            {
                return -1;
            }
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("XMAT telemetry: FileSizeUnavailable");
                return -1;
            }
        }

        private static void FileDialogCancelled(TelemetryOperationKind kind)
        {
            XmatTelemetryService.Current.Use(TelemetryFeature.CaptureFiles);
            XmatTelemetryService.Current.Track(new(TelemetryEventKind.Counter, TelemetryFeature.CaptureFiles,
                Operation: kind, Outcome: TelemetryOutcome.Cancelled, Count: 1, EntryPoint: TelemetryEntryPoint.Menu));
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
