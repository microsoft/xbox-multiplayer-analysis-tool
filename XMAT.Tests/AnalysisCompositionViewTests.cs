// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Reflection;
using System.Resources;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.SharedInterfaces;
using XMAT.Tests.DesignSystem;
using XMAT.WebServiceCapture;
using XMAT.XboxLiveCaptureAnalysis;
using XMAT.XboxLiveCaptureAnalysis.Models;
using XMAT.XboxLiveCaptureAnalysis.ReportModels.PerEndpointReport;

namespace XMAT.Tests
{
    // The analysis note and the report page word the analysis's own counts (CaptureAnalysisInterpretation); counts that
    // aren't available are said to be, never shown as zeros.
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class AnalysisCompositionViewTests : IDisposable
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        private readonly CaptureUiApplicationFixture _application;
        private readonly string _directory = Path.Join(
            AppContext.BaseDirectory,
            "HeadlessTestArtifacts",
            "AnalysisComposition-" + Guid.NewGuid().ToString("N"));

        public AnalysisCompositionViewTests(CaptureUiApplicationFixture application)
        {
            _application = application;
        }

        // Analyzed as the GUI does; the report page's script holds the same counts, with nothing private.
        [Fact]
        public async Task Note_WordsTheAnalysisCounts_AndTheReportPageReadsTheSameCounts()
        {
            Directory.CreateDirectory(_directory);
            string capture = AnalysisInterpretationTestData.WriteXmatcap(_directory, "interpretation.xmatcap");

            (AnalysisRunModel run, ECaptureAnalyzerResult result, string output) = await RunAsync(capture);

            Assert.Equal(ECaptureAnalyzerResult.Success, result);
            string expected = JsonSerializer.Serialize(AnalysisInterpretationTestData.ExpectedAll, Web);
            _application.Run(window =>
            {
                var results = Assert.IsType<AnalysisResultsModel>(run.AnalysisData);
                Assert.Equal(expected, JsonSerializer.Serialize(results.CanonicalAnalysis.Interpretation, Web));
                var view = new AnalysisReportsView { DataContext = results };
                WpfTestHost.Show(window, view);
                var summary = (TextBlock)view.FindName("InterpretationSummaryText");
                var timing = (TextBlock)view.FindName("InterpretationTimingText");

                Assert.Equal(Visibility.Visible, ((FrameworkElement)view.FindName("InterpretationNote")).Visibility);
                Assert.Equal(
                    "Sessions analyzed: 6 (No recorded intervention: 3, Mock: 1, Aborted: 1, Unknown: 1). " +
                    "Became service calls: 5; not converted: 1. Managed replay hops: 2 (sends: 1). " +
                    "Sessions that XMAT answered or ended are included, as all others are.",
                    summary.Text);
                Assert.Equal(Visibility.Visible, timing.Visibility);
                Assert.Equal(
                    "Times are captured elapsed time, from each request to its response as XMAT recorded them: they can " +
                    "include local responses, configured delays and pauses, and aren't server latency. " +
                    "With a time: 5 (No recorded intervention: 3, Mock: 1, Unknown: 1). Without a valid time: 1 (Aborted: 1).",
                    timing.Text);
                Assert.Equal(summary.Text, UIElementAutomationPeer.CreatePeerForElement(summary).GetName());
                Assert.Equal(timing.Text, UIElementAutomationPeer.CreatePeerForElement(timing).GetName());
                AssertNothingPrivate(summary.Text + timing.Text);
                window.Content = null;
            });

            string script = File.ReadAllText(Path.Join(output, "analysis-interpretation.js"));
            Assert.StartsWith("var analysisInterpretation = ", script, StringComparison.Ordinal);
            int start = script.IndexOf('{', StringComparison.Ordinal);
            string json = script[start..(script.LastIndexOf('}') + 1)];
            Assert.True(
                JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(json)),
                $"The report page reads {json}, not the analysis's {expected}.");
            AssertNothingPrivate(script);
            string index = File.ReadAllText(Path.Join(output, "index.html"));
            Assert.Contains("id=\"analysisInterpretation\"", index, StringComparison.Ordinal);
            Assert.Contains("loadAnalysisInterpretation(", index, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true, 1)]
        [InlineData(true, 2.25)]
        [InlineData(false, 1)]
        [InlineData(false, 2.25)]
        public async Task DefaultAnalysisPane_KeepsReportContentAndNoteReachable(bool newLook, double scale)
        {
            Directory.CreateDirectory(_directory);
            string capture = AnalysisInterpretationTestData.WriteXmatcap(_directory, "pane.xmatcap");
            var (run, result, _) = await RunAsync(capture);
            Assert.Equal(ECaptureAnalyzerResult.Success, result);
            _application.Run(window =>
            {
                bool previous = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    var look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    TextScale.Apply(look, scale);
                    window.Resources = look;
                    window.FontSize = newLook ? (double)look["BaseFontSize"] : window.FontSize * scale;
                    window.Width = 900;
                    var model = new CaptureAppModel();
                    run.Header = "Analysis";
                    model.AnalysisRuns.Add(run);
                    // MainWindow's initial splitter allocation includes the title and the analysis run tabs.
                    var pane = new CaptureAnalysisControl { DataContext = model, Height = newLook ? 174 : 200 };
                    WpfTestHost.Show(window, pane);
                    var view = Assert.Single(DesignSystemWindowTests.Descendants(pane).OfType<AnalysisReportsView>());
                    var tabs = (TabControl)view.FindName("ReportTabs");
                    tabs.SelectedItem = tabs.Items.OfType<PerEndpointReportModel>().First();
                    WpfTestHost.Pump();
                    var content = (ContentPresenter)tabs.Template.FindName("PART_SelectedContentHost", tabs);
                    var report = Assert.Single(DesignSystemWindowTests.Descendants(content).OfType<PerEndpointReportView>());
                    var title = (TextBlock)report.FindName("SummaryLabel");
                    var viewport = Assert.IsType<ScrollViewer>(report.Content);
                    double bottom = content.TranslatePoint(new Point(0, content.ActualHeight), pane).Y;
                    Assert.True(title.IsVisible && title.ActualHeight > 0 && viewport.ViewportHeight >= title.ActualHeight &&
                        viewport.ViewportWidth >= title.ActualWidth - 1 &&
                        title.TranslatePoint(new Point(0, title.ActualHeight), viewport).Y <= viewport.ViewportHeight + 1 &&
                        bottom <= pane.ActualHeight + 1,
                        $"Pane {pane.ActualHeight}, view {view.ActualHeight}, title {title.ActualHeight}, " +
                        $"tabs {tabs.ActualHeight}, viewport {viewport.ViewportWidth} x {viewport.ViewportHeight}, bottom {bottom}");

                    var scroll = (ScrollViewer)view.FindName("NoteScroll");
                    Assert.True(scroll.ViewportHeight >= title.ActualHeight && scroll.IsTabStop);
                    Assert.Equal("Session counts and captured elapsed time", UIElementAutomationPeer.CreatePeerForElement(scroll).GetName());
                    Assert.True(view.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
                    Assert.True(scroll.IsKeyboardFocused);
                    if (scale > 1)
                    {
                        Assert.True(scroll.ScrollableHeight > 0);
                    }

                    int pages = (int)Math.Ceiling(scroll.ExtentHeight / scroll.ViewportHeight);
                    for (int page = 0; page < pages; page++)
                    {
                        scroll.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(scroll), 0, Key.PageDown)
                        {
                            RoutedEvent = Keyboard.KeyDownEvent
                        });
                        WpfTestHost.Pump();
                    }
                    Assert.Equal(scroll.ScrollableHeight, scroll.VerticalOffset, 1);
                    var timing = (TextBlock)view.FindName("InterpretationTimingText");
                    Assert.InRange(timing.TranslatePoint(new Point(0, timing.ActualHeight), scroll).Y, 1, scroll.ActualHeight + 1);
                    Assert.True(scroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                    Assert.True(tabs.IsKeyboardFocusWithin);

                    ((AnalysisResultsModel)run.AnalysisData).MarkSourceStale();
                    WpfTestHost.Pump();
                    Assert.Equal(0, scroll.VerticalOffset);
                    Assert.True(((TextBlock)view.FindName("SourceStaleBanner")).IsVisible);
                }
                finally
                {
                    window.Content = null;
                    LookState.Current.IsNewLook = previous;
                }
            });
        }

        // A name that isn't a kind counts as Unknown, and an exclusion the note doesn't know isn't taken for none.
        [Fact]
        public void Note_SaysWhenTheCountsArentAvailable_AndTakesNoUnknownValueForAKnownOne()
        {
            _application.Run(window =>
            {
                var view = new AnalysisReportsView { DataContext = Complete(interpretation: null) };
                WpfTestHost.Show(window, view);
                var summary = (TextBlock)view.FindName("InterpretationSummaryText");
                var timing = (TextBlock)view.FindName("InterpretationTimingText");

                Assert.Equal(Visibility.Visible, ((FrameworkElement)view.FindName("InterpretationNote")).Visibility);
                Assert.Equal(
                    "How these sessions were answered, and which have a captured elapsed time, isn't available for this analysis.",
                    summary.Text);
                Assert.Equal(Visibility.Collapsed, timing.Visibility);
                Assert.DoesNotMatch(new Regex("[0-9]"), summary.Text);

                view.DataContext = new AnalysisResultsModel();
                WpfTestHost.Pump();
                Assert.Equal(Visibility.Collapsed, ((ScrollViewer)view.FindName("NoteScroll")).Visibility);
                Assert.Equal(view.ActualWidth, ((TabControl)view.FindName("ReportTabs")).ActualWidth, 1);

                CaptureAnalysisInterventionCount[] counts =
                {
                    new("None", 2), new("Unknown", 1), new("NotAKind", 2), new("AutoResponder", 0),
                };
                view.DataContext = Complete(new CaptureAnalysisInterpretation(
                    5,
                    counts,
                    5,
                    0,
                    new CaptureAnalysisDurationSamples(
                        "capturedElapsedTime", 5, 0, counts, Array.Empty<CaptureAnalysisInterventionCount>()),
                    0,
                    0,
                    "byIntervention"));
                WpfTestHost.Pump();

                Assert.Equal(
                    "Sessions analyzed: 5 (No recorded intervention: 2, Unknown: 3). Became service calls: 5; not converted: 0. " +
                    "Whether sessions that XMAT answered or ended were left out isn't recorded.",
                    summary.Text);
                Assert.EndsWith(
                    "With a time: 5 (No recorded intervention: 2, Unknown: 3). Without a valid time: 0.",
                    timing.Text,
                    StringComparison.Ordinal);
                window.Content = null;
            });

            static AnalysisResultsModel Complete(CaptureAnalysisInterpretation interpretation)
            {
                var results = new AnalysisResultsModel
                {
                    CanonicalAnalysis = new XboxLiveAnalysisResult(null, new Dictionary<string, long>(), 0, 0)
                    {
                        Interpretation = interpretation,
                    },
                };
                results.ActiveProcessStep = AnalysisResultsModel.ProcessStep.Complete;
                return results;
            }
        }

        [Fact]
        public void ReportPage_NamesEveryKindAsTheNoteDoes_AndWritesOnlyText()
        {
            Localization.LoadLanguage("en-us");
            string script = PackagedReportFile("report_view.js");
            int start = script.IndexOf("var interventionKinds", StringComparison.Ordinal);
            int end = script.IndexOf("function StatsPage()", StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start, "report_view.js doesn't show how the analyzed sessions were answered.");
            string interpretation = script[start..end];
            Dictionary<string, string> named = Regex.Matches(interpretation, "\\{ kind: \"(?<kind>\\w+)\", name: \"(?<name>[^\"]+)\"")
                .ToDictionary(match => match.Groups["kind"].Value, match => match.Groups["name"].Value);

            Assert.Equal(
                Enum.GetValues<ResponseInterventionKind>().Select(kind => kind.ToString()).Order(StringComparer.Ordinal),
                named.Keys.Order(StringComparer.Ordinal));
            foreach (ResponseInterventionKind kind in Enum.GetValues<ResponseInterventionKind>())
            {
                Assert.Equal(InterventionText.Name(kind), named[kind.ToString()]);
            }

            Assert.DoesNotMatch(new Regex("\\.html\\(|innerHTML|outerHTML|insertAdjacentHTML|document\\.write"), interpretation);
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        private static void AssertNothingPrivate(string text)
        {
            Assert.DoesNotContain(AnalysisInterpretationTestData.Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain(AnalysisInterpretationTestData.RuleId.ToString("D"), text, StringComparison.OrdinalIgnoreCase);
        }

        private static string PackagedReportFile(string name)
        {
            Assembly product = typeof(AnalysisResultsModel).Assembly;
            using Stream resources = product.GetManifestResourceStream(product.GetName().Name + ".g.resources");
            Assert.NotNull(resources);
            using var set = new ResourceSet(resources);
            foreach (DictionaryEntry entry in set)
            {
                if (entry.Key is string key && key.EndsWith("html/xlta/" + name, StringComparison.OrdinalIgnoreCase))
                {
                    using var reader = new StreamReader((Stream)entry.Value);
                    return reader.ReadToEnd();
                }
            }

            Assert.Fail($"{name} is not packaged with the product.");
            return null;
        }

        // From a capture tab that loaded it, as the GUI does.
        private async Task<(AnalysisRunModel Run, ECaptureAnalyzerResult Result, string Output)> RunAsync(string capture)
        {
            string outputRoot = Path.Join(_directory, "output-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outputRoot);
            using var database = new SqLtReadonlyDatabase(capture);
            XboxLiveCaptureAnalyzer analyzer = null;
            AnalysisRunModel run = null;
            Task<ECaptureAnalyzerResult> completion = null;
            _application.Run(window =>
            {
                var controller = new WebServiceDeviceCaptureController(
                    AnalysisInterpretationTestData.Device, DeviceType.Unknown, true);
                controller.LoadCaptureDataset(database.TableByName(WebServiceCaptureMethod.TableName).Dataset);
                analyzer = new XboxLiveCaptureAnalyzer(AppContext.BaseDirectory, () => outputRoot);
                analyzer.Initialize(new CaptureAppModel(System.Windows.Application.Current.Dispatcher));
                run = new AnalysisRunModel(analyzer, DateTime.UtcNow.ToFileTimeUtc());
                completion = analyzer.RunAsync(run, controller);
            });

            try
            {
                ECaptureAnalyzerResult result = await completion.WaitAsync(TimeSpan.FromSeconds(30));
                return (run, result, Path.Join(outputRoot, $"xlca_{run.Id}"));
            }
            finally
            {
                analyzer?.Shutdown();
            }
        }
    }
}
