// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using XMAT.Models;
using XMAT.NetworkTrace;
using XMAT.NetworkTraceCaptureAnalysis;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.XboxLiveCaptureAnalysis;

namespace XMAT
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private readonly Logger _unhandledLog = new();
        private XboxProxySessions _xboxSessions;

        private void Application_Startup(object sender, StartupEventArgs e)
        {
            // must be first
            Localization.LoadLanguage(CaptureAppModel.AppModel.PreferencesModel.Language);

            ThemeManager.ApplyTheme(CaptureAppModel.AppModel.PreferencesModel.Theme);
            SystemParameters.StaticPropertyChanged += SystemParameters_StaticPropertyChanged;

            InitializeExceptionHandlers();
            // Before any proxy, certificate or database initialization.
            RecoverProxySettings();
            InitializeDataLayer();
            InitializeCaptureMethods();
            InitializeCaptureAnalyzers();
            TrackXboxCaptures();
            SessionEnding += Application_SessionEnding;
        }

        // Windows ending the session closes XMAT without the main window's Closing, which would cancel a running replay
        // and wait for it: cancel it here, without waiting, since its rows are added on this thread. This handler never
        // cancels the session end (e.Cancel stays false), so XMAT always exits and BeginShutdown, which is terminal, is
        // safe here. A handler that may cancel it must first add a reversible preparation instead (BeginShutdown).
        private void Application_SessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            CaptureAppModel.AppModel.BeginShutdown();
        }

        // Windows high contrast was turned on or off, or another contrast theme was chosen. The theme is applied again
        // after the system colors that change with it are updated.
        private void SystemParameters_StaticPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => ThemeManager.ApplyTheme(ThemeManager.CurrentTheme)));
            }
        }

        private void InitializeExceptionHandlers()
        {
            _unhandledLog.InitLog("unhandled.log", LogLevel.DEBUG);

            // These end the process, so the Windows proxy is restored before any logging or dialog.
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                PcProxyRecovery.Current.TryRecoverAfterFatalError();
                PublicUtilities.CollectLogs();
                UnhandledExceptionHandler(e.ExceptionObject as Exception);

                ShowUnhandledExceptionMessage(e.ExceptionObject);
            };
            Dispatcher.UnhandledException += (s, e) =>
            {
                PcProxyRecovery.Current.TryRecoverAfterFatalError();
                UnhandledExceptionHandler(e.Exception);
            };
            Current.DispatcherUnhandledException += (s, e) =>
            {
                PcProxyRecovery.Current.TryRecoverAfterFatalError();
                UnhandledExceptionHandler(e.Exception);
            };
            // Unobserved task exceptions do not end the process, so capture keeps its proxy.
            TaskScheduler.UnobservedTaskException += (s, e) => { UnhandledExceptionHandler(e.Exception); };
        }

        // The message of an exception that ends XMAT, in the new look on the UI thread, with the exception under Details.
        // An exception on another thread shows its message on that thread, in the Windows message box, as it always has:
        // the thread still holds its locks, and waiting for the UI thread, which may be waiting for one of them, could keep
        // XMAT from ending.
        internal static void ShowUnhandledExceptionMessage(object exceptionObject) =>
            MessageWindow.Show(
                Localization.GetLocalizedString("UNHANDLED_EXCEPTION_HANDLER_MESSAGE", exceptionObject),
                Localization.GetLocalizedString("UNHANDLED_EXCEPTION_HANDLER_TITLE"), MessageBoxButton.OK, MessageBoxImage.Error,
                details: new MessageDetails(
                    exceptionObject?.ToString(), Localization.GetLocalizedString("UNHANDLED_EXCEPTION_HANDLER_SUMMARY")),
                onCallingThread: true);

        private void RecoverProxySettings()
        {
            try
            {
                PcProxyRecovery.Current.GuardLost += (result, nonce) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    // A capture started since then has its own guard, so the notice no longer applies.
                    if (PcProxyRecovery.Current.IsSuperseded(nonce))
                    {
                        return;
                    }
                    MessageWindow.Show(
                        Localization.GetLocalizedString(result switch
                        {
                            RecoveryResult.Restored or RecoveryResult.NotNeeded => "PROXY_RECOVERY_GUARD_LOST",
                            RecoveryResult.SettingsChanged => "PROXY_RECOVERY_GUARD_LOST_CHANGED",
                            _ => "PROXY_RECOVERY_GUARD_LOST_UNRESTORED"
                        }),
                        Localization.GetLocalizedString("PROXY_RECOVERY_TITLE"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }));
                var abandoned = PcProxyRecovery.Current.HealAtStartup();
                if (abandoned != null &&
                    MessageWindow.Show(
                        Localization.GetLocalizedString("PROXY_RECOVERY_ABANDONED_MESSAGE", abandoned.Server),
                        Localization.GetLocalizedString("PROXY_RECOVERY_TITLE"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        labels: new MessageLabels(
                            Localization.GetLocalizedString("PROXY_RECOVERY_ABANDONED_ACTION"),
                            Localization.GetLocalizedString("PROXY_RECOVERY_ABANDONED_DECLINE"))) == MessageBoxResult.Yes)
                {
                    PcProxyRecovery.Current.DisableAbandonedProxy(abandoned);
                }
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Could not recover the Windows proxy settings at startup: {ex}");
            }
            try
            {
                var abandoned = XboxProxySessions.FindAbandoned(PcProxyRecovery.DefaultDirectory);
                if (abandoned.Consoles.Count > 0)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => OfferXboxProxyDisable(abandoned)));
                }
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Could not check for Xbox captures that ended unexpectedly: {ex}");
            }
        }

        // Consoles are only contacted, and restarted, after the user agrees. The records are removed once the
        // offer is answered, so a start that ends before then offers it again.
        private async void OfferXboxProxyDisable(AbandonedXboxSessions abandoned)
        {
            var answer = MessageWindow.Show(
                Localization.GetLocalizedString("PROXY_RECOVERY_XBOX_MESSAGE", string.Join(", ", abandoned.Consoles)),
                Localization.GetLocalizedString("PROXY_RECOVERY_XBOX_TITLE"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                labels: new MessageLabels(
                    Localization.GetLocalizedString("PROXY_RECOVERY_XBOX_ACTION"),
                    Localization.GetLocalizedString("PROXY_RECOVERY_XBOX_DECLINE")));
            XboxProxySessions.Acknowledge(abandoned);
            if (answer != MessageBoxResult.Yes || !GDKXHelper.IsGDKXInstalled(true))
            {
                return;
            }
            foreach (var console in abandoned.Consoles)
            {
                try
                {
                    if (await CaptureUtilities.DisableXboxProxyAsync(console))
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"Could not disable the proxy on {console}: {ex}");
                }
                MessageWindow.Show(
                    Localization.GetLocalizedString("PROXY_RECOVERY_XBOX_FAILED", console),
                    Localization.GetLocalizedString("PROXY_ERROR_CONNECTION"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void TrackXboxCaptures()
        {
            _xboxSessions = new XboxProxySessions(PcProxyRecovery.DefaultDirectory, ProcessIdentity.Current);
            void Track(ICaptureDeviceContext context)
            {
                if (context.DeviceType == DeviceType.XboxConsole &&
                    context.CaptureController is WebServiceDeviceCaptureController controller)
                {
                    controller.PropertyChanged += (s, e) =>
                    {
                        if (e.PropertyName == nameof(WebServiceDeviceCaptureController.IsRunning))
                        {
                            _xboxSessions.SetCapturing(controller.DeviceName, controller.IsRunning);
                        }
                    };
                }
            }
            foreach (var context in CaptureAppModel.AppModel.CaptureDeviceContexts)
            {
                Track(context);
            }
            CaptureAppModel.AppModel.CaptureDeviceContexts.CollectionChanged += (s, e) =>
            {
                // A tab moved to another place is already tracked.
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move)
                {
                    return;
                }

                foreach (var context in e.NewItems?.OfType<ICaptureDeviceContext>() ?? Enumerable.Empty<ICaptureDeviceContext>())
                {
                    Track(context);
                }
            };
        }

        private void InitializeDataLayer()
        {
            CaptureAppModel.AppModel.InitializeDatabase();
        }

        private void InitializeCaptureMethods()
        {
            WebServiceCaptureMethod.Method.Initialize(CaptureAppModel.AppModel);
            NetworkTraceCaptureMethod.Method.Initialize(CaptureAppModel.AppModel);

            // initialize the preferences
            CaptureAppModel.AppModel.PreferencesModel.WebProxyCapturePreferences =
                WebServiceCaptureMethod.Method.PreferencesModel;
            CaptureAppModel.AppModel.PreferencesModel.NetworkCapturePreferences =
                NetworkTraceCaptureMethod.Method.PreferencesModel;
            CaptureAppModel.AppModel.PreferencesModel.NetworkAnalysisPreferences =
                NetworkTraceCaptureAnalyzer.Analyzer.PreferencesModel;
        }

        private void InitializeCaptureAnalyzers()
        {
            InitializeCaptureAnalyzer(XboxLiveCaptureAnalyzer.Analyzer);
            InitializeCaptureAnalyzer(NetworkTraceCaptureAnalyzer.Analyzer);
            // TODO: initialize the analyzer preferences
        }

        private void InitializeCaptureAnalyzer(ICaptureAnalyzer analyzer)
        {
            try
            {
                CaptureAppModel.AppModel.AddCaptureAnalyzer(analyzer);
            }
            catch (Exception ex)
            {
                // some kind of application error message should be displayed
                MessageWindow.Show(
                    ex.Message,
                    Localization.GetLocalizedString("RUN_ANALYZER_EXCEPTION", analyzer.Description),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void ShutdownDataLayer()
        {
            CaptureAppModel.AppModel.ActiveDatabase.Shutdown();
        }

        private void ShutdownCaptureMethods()
        {
            WebServiceCaptureMethod.Method.Shutdown();
            NetworkTraceCaptureMethod.Method.Shutdown();
        }

        private void ShutdownCaptureAnalyzers()
        {
            foreach (ICaptureAnalyzer analyzer in CaptureAppModel.AppModel.CaptureAnalyzers)
            {
                analyzer.Shutdown();
            }
        }

        private void ShutdownExceptionHandlers()
        {
            if (_unhandledLog != null)
            {
                _unhandledLog.CloseLog();
            }
        }

        private void Application_Exit(object sender, ExitEventArgs e)
        {
            // Application.Shutdown, as when XMAT restarts as administrator, ignores a cancelled Closing and does not wait for
            // a running replay either: cancel it, without waiting, before the capture methods and the database go away.
            CaptureAppModel.AppModel.BeginShutdown();
            ShutdownCaptureAnalyzers();
            ShutdownCaptureMethods();
            _xboxSessions?.Clear();
            ShutdownDataLayer();
            ShutdownExceptionHandlers();
        }

        private void UnhandledExceptionHandler(Exception e)
        {
            _unhandledLog.Log(0, LogLevel.FATAL, $"Unhandled exception: {e}");
        }
    }
}
