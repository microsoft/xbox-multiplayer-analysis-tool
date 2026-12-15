// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using XMAT.XboxLiveCaptureAnalysis.ReportModels.StatsReport;

namespace XMAT.XboxLiveCaptureAnalysis
{
    // The Stats Report: a page of the analysis's report files, in WebView2. The page draws itself in its own dark colors,
    // which the original look keeps. The new look gives it the colors of its theme's roles, its data colors and its type
    // sizes (report_view.js, xmatApplyTheme): before the page loads, so it draws in them, and again as the theme or the
    // look changes.
    public partial class StatsReportView : UserControl
    {
        // The roles and sizes the page takes, by their names in the page's theme: the panel it sits on, the well its charts
        // and table sit in, the header band of a table, text, lines, the neutral bars of the histograms, scroll bars, and
        // the edge of a notice.
        private static readonly (string Name, string Key)[] ThemeResources =
        {
            ("page", "SurfacePanelBrush"),
            ("well", "SurfaceWellBrush"),
            ("canvas", "SurfaceCanvasBrush"),
            ("text", "TextPrimaryBrush"),
            ("textSecondary", "TextSecondaryBrush"),
            ("border", "BorderSubtleBrush"),
            ("bar", "ColumnHeaderDividerBrush"),
            ("thumb", "BorderStrongBrush"),
            ("track", "ScrollBarBackgroundBrush"),
            ("notice", "WarningFillBrush"),
            ("fontSize", "BaseFontSize"),
            ("titleSize", "SectionTitleFontSize"),
        };

        // The colors of the Calls Per Second chart's lines, one per endpoint in turn: the accent of the app's chart lines,
        // then its other data colors, the error color last. The chart varies them for more endpoints, and its legend names
        // each line.
        private static readonly string[] SeriesKeys =
        {
            "AccentBrush", "SuccessFillBrush", "WarningFillBrush", "NeutralFillBrush", "ErrorFillBrush",
        };

        // Each resource the page takes, held on the view by resource reference, so a change of theme or look reaches it.
        private static readonly Dictionary<string, DependencyProperty> Holders = ThemeResources.Select(resource => resource.Key)
            .Concat(SeriesKeys)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(key => key, key => DependencyProperty.Register("Theme" + key, typeof(object), typeof(StatsReportView)),
                StringComparer.Ordinal);

        private static readonly HashSet<DependencyProperty> HolderProperties = Holders.Values.ToHashSet();

        private bool _themeQueued;
        private bool _themed;
        private string _themeScriptId;
        private Task _themeShown = Task.CompletedTask;

        public StatsReportView()
        {
            InitializeComponent();
            DataContextChanged += StatsReportView_DataContextChanged;
            foreach ((string key, DependencyProperty holder) in Holders)
            {
                SetResourceReference(holder, key);
            }

            PropertyChangedEventManager.AddHandler(LookState.Current, LookState_Changed, nameof(LookState.IsNewLook));
            webView.CoreWebView2InitializationCompleted += WebView_CoreWebView2InitializationCompleted;
        }

        private void StatsReportView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // Report tab switches detach this view and clear its inherited context;
            // WebView2 throws if Source is reset to null, so keep the current report.
            if (e.NewValue is StatsReportModel model &&
                Uri.TryCreate(model.ReportUrl, UriKind.Absolute, out var reportUri))
            {
                webView.Source = reportUri;
            }
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (HolderProperties.Contains(e.Property))
            {
                QueueTheme();
            }
        }

        private void LookState_Changed(object sender, PropertyChangedEventArgs e) => QueueTheme();

        private void WebView_CoreWebView2InitializationCompleted(object sender, CoreWebView2InitializationCompletedEventArgs e)
        {
            if (e.IsSuccess)
            {
                webView.CoreWebView2.NavigationCompleted += (_, _) => QueueTheme();
                ShowTheme();
            }
        }

        // Shows the theme once, after the changes that arrive together, such as a new theme's every role.
        private void QueueTheme()
        {
            if (_themeQueued)
            {
                return;
            }

            _themeQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _themeQueued = false;
                ShowTheme();
            }));
        }

        // One at a time, so the page always ends up in the theme shown last.
        private void ShowTheme() => _themeShown = ShowThemeAfter(_themeShown);

        private async Task ShowThemeAfter(Task previous)
        {
            await previous;
            CoreWebView2 core;
            try
            {
                core = webView.CoreWebView2;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            string theme = LookState.Current.IsNewLook ? ThemeJson() : null;
            if (core == null || (theme == null && !_themed))
            {
                return;
            }

            try
            {
                if (_themeScriptId != null)
                {
                    core.RemoveScriptToExecuteOnDocumentCreated(_themeScriptId);
                    _themeScriptId = null;
                }

                if (theme != null)
                {
                    _themeScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync($"window.xmatReportTheme = {theme};");
                }

                _themed = theme != null;
                await core.ExecuteScriptAsync($"window.xmatApplyTheme && window.xmatApplyTheme({theme ?? "null"});");
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // The page or its browser closed with the view; the next page loads in the theme the view has then.
            }
        }

        // The theme the page takes, as a script's object: each role as a CSS color, the series' colors in turn and the
        // sizes in pixels. A resource the view can't find is left out, and the page keeps its own value for it.
        private string ThemeJson()
        {
            var theme = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach ((string name, string key) in ThemeResources)
            {
                object value = Css(Resource(key));
                if (value != null)
                {
                    theme[name] = value;
                }
            }

            theme["series"] = SeriesKeys.Select(key => Css(Resource(key))).Where(color => color != null).ToArray();
            return JsonSerializer.Serialize(theme);
        }

        private object Resource(string key) => GetValue(Holders[key]);

        private static object Css(object resource) => resource switch
        {
            SolidColorBrush brush => string.Create(CultureInfo.InvariantCulture,
                $"rgba({brush.Color.R},{brush.Color.G},{brush.Color.B},{Math.Round(brush.Color.A / 255.0 * brush.Opacity, 3)})"),
            double size => size,
            _ => null,
        };
    }
}
