// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using CaptureAnalysisEngine;
using XMAT.Models;
using XMAT.NetworkTraceCaptureAnalysis;
using XMAT.NetworkTraceCaptureAnalysis.Models;
using XMAT.XboxLiveCaptureAnalysis;
using XMAT.XboxLiveCaptureAnalysis.ReportModels.PerEndpointReport;
using XMAT.XboxLiveCaptureAnalysis.ReportModels.RuleDataModels;
using XMAT.XboxLiveCaptureAnalysis.ReportViews.RuleDataViews;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class AnalysisReportAccessibilityTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public AnalysisReportAccessibilityTests(CaptureUiApplicationFixture application) => _application = application;

        // A count is not told by color alone: the new look shows its level, and both looks name it.
        [Fact]
        public void IssueCounts_NameTheirLevelAndTakeTheThemeColorsForIt()
        {
            _application.Run(window =>
            {
                bool newLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    var view = new PerEndpointReportView { DataContext = new PerEndpointReportModel(new CaptureAppModel(), "source", Report()) };
                    WpfTestHost.Show(window, view);
                    List<Button> counts = Descendants(view).OfType<Button>().Where(button => IssueBadge.GetCount(button) != null).ToList();
                    Button errors = counts.Single(button => IssueBadge.GetCount(button).RuleName == BatchFrequencyRule.DisplayName);
                    Button warning = counts.Single(button => IssueBadge.GetCount(button).RuleName == RepeatedCallsRule.DisplayName);
                    Button none = counts.First(button => IssueBadge.GetCount(button).IssueLevel == ViolationLevel.Info);
                    TextBlock detail = Descendants(view).OfType<TextBlock>()
                        .Single(text => IssueBadge.GetCount(text)?.RuleName == BatchFrequencyRule.DisplayName);
                    string threeErrors = Localization.GetLocalizedString("LTA_ISSUE_COUNT_ERRORS", 3);
                    string name = UIElementAutomationPeer.CreatePeerForElement(errors).GetName();

                    Assert.Equal(threeErrors, errors.Content);
                    Assert.Equal(Localization.GetLocalizedString("LTA_ISSUE_COUNT_WARNING", 1), warning.Content);
                    Assert.Equal("0", none.Content);
                    Assert.Equal(threeErrors, detail.Text);
                    Assert.Contains(BatchFrequencyRule.DisplayName, name);
                    Assert.Contains(threeErrors, name);
                    Assert.Equal(name, errors.ToolTip);
                    Assert.Equal(threeErrors, UIElementAutomationPeer.CreatePeerForElement(detail).GetName());
                    Assert.DoesNotContain("NO_IMPL_", name + Localization.GetLocalizedString("LTA_ISSUE_COUNT_NONE"));
                    // The new look colors each level with its status role; Info counts are good news.
                    foreach (var (element, role) in new (FrameworkElement, string)[]
                        { (errors, "Error"), (warning, "Warning"), (none, "Success"), (detail, "Error") })
                    {
                        Assert.Same(element.FindResource($"{role}SoftBrush"),
                            element is TextBlock text ? text.Background : ((Control)element).Background);
                        Assert.Same(element.FindResource($"{role}TextBrush"),
                            element is TextBlock label ? label.Foreground : ((Control)element).Foreground);
                    }

                    // The original look keeps its issue colors.
                    LookState.Current.IsNewLook = false;
                    window.Resources["IssueErrorBackgroundBrush"] = Brushes.Purple;
                    WpfTestHost.Pump();
                    Assert.Equal("3", errors.Content);
                    Assert.Equal("3", detail.Text);
                    Assert.Equal(name, UIElementAutomationPeer.CreatePeerForElement(errors).GetName());
                    Assert.Same(Brushes.Purple, errors.Background);
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                }
            });
        }

        [Fact]
        public void RuleViolations_NameTheIconAndTheRequestButtons()
        {
            _application.Run(window =>
            {
                var view = new XboxLiveCaptureAnalysis.ReportViews.Controls.RuleViolationDetail
                {
                    DataContext = Report().EndpointReportData[0].RuleReportData[0].Violations[0]
                };
                WpfTestHost.Show(window, view);
                ((Expander)view.FindName("EndpointRuleExpanderTemplate")).IsExpanded = true;
                WpfTestHost.Pump();

                string icon = UIElementAutomationPeer.CreatePeerForElement(Descendants(view).OfType<Image>().Single()).GetName();
                Assert.Equal(Localization.GetLocalizedString("LTA_VIOLATION_ICON_NAME"), icon);
                Button request = Descendants(view).OfType<Button>().Single();
                string name = UIElementAutomationPeer.CreatePeerForElement(request).GetName();
                Assert.Equal(Localization.GetLocalizedString("LTA_GO_TO_REQUEST", 42), name);
                Assert.Equal(name, request.ToolTip);
                Assert.DoesNotContain("NO_IMPL_", icon + name);
            });
        }

        // A known kind is a routine label between request number and URI, described in its tooltip and the button's help
        // text; an unknown name has only help text; none and uncaptured calls show nothing. The URIs stay lined up.
        [Fact]
        public void RuleViolations_LabelWhatXmatDidInTheServersPlace()
        {
            _application.Run(window =>
            {
                Localization.LoadLanguage("en-us");
                string mock = "Mock response: an AutoResponder rule answered this request, and the server wasn't contacted.";
                string unknown = Localization.GetLocalizedString("STATUS_INTERVENTION_UNKNOWN_DESCRIPTION");
                var calls = new (string Intervention, string Label, string Help)[]
                {
                    ("AutoResponder", "Mock", mock),
                    ("None", null, null),
                    ("Unknown", null, unknown),
                    ("NotAKind", null, unknown),
                    (null, null, null),
                };
                var violation = new RuleViolationData { Level = "Error", Summary = "Batch calls close together" };
                for (int index = 0; index < calls.Length; index++)
                {
                    violation.CallData.Add(new ViolationCallData
                    {
                        Id = (uint)(41 + index),
                        UriMethod = "GET https://sessiondirectory.xboxlive.com/",
                        Intervention = calls[index].Intervention,
                    });
                }

                bool newLook = LookState.Current.IsNewLook;
                try
                {
                    foreach (bool look in new[] { true, false })
                    {
                        LookState.Current.IsNewLook = look;
                        var view = new XboxLiveCaptureAnalysis.ReportViews.Controls.RuleViolationDetail { DataContext = violation };
                        WpfTestHost.Show(window, view);
                        ((Expander)view.FindName("EndpointRuleExpanderTemplate")).IsExpanded = true;
                        WpfTestHost.Pump();

                        List<Button> requests = Descendants(view).OfType<Button>().ToList();
                        Assert.Equal(calls.Length, requests.Count);
                        var uris = new List<double>();
                        for (int index = 0; index < calls.Length; index++)
                        {
                            var row = (Grid)VisualTreeHelper.GetParent(requests[index]);
                            var label = (TextBlock)row.Children[1];
                            var uri = (TextBlock)row.Children[2];
                            string shown = label.Visibility == Visibility.Visible ? label.Text : null;
                            string help = UIElementAutomationPeer.CreatePeerForElement(requests[index]).GetHelpText();
                            Assert.True(shown == calls[index].Label,
                                $"A call with {calls[index].Intervention ?? "no name"} shows \"{shown}\", not \"{calls[index].Label}\".");
                            // Without a description, the button's help text is at most its tooltip, as for any button.
                            Assert.True(
                                calls[index].Help == null
                                    ? string.IsNullOrEmpty(help) || help == (string)requests[index].ToolTip
                                    : help == calls[index].Help,
                                $"A call with {calls[index].Intervention ?? "no name"} has the help text \"{help}\".");
                            Assert.Equal(calls[index].Label == null ? null : calls[index].Help, shown == null ? null : label.ToolTip);
                            Assert.Same(label.FindResource("TextSecondaryBrush"), label.Foreground);
                            uris.Add(uri.TranslatePoint(new Point(), view).X);
                        }

                        Assert.All(uris, x => Assert.Equal(uris[0], x, 1));
                        window.Content = null;
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                }
            });
        }

        [Fact]
        public void AnalysisTables_HaveNamesAndNetworkChecksTakeTheIssueColors()
        {
            _application.Run(window =>
            {
                var report = new PerEndpointReportView { DataContext = new PerEndpointReportModel(new CaptureAppModel(), "source", Report()) };
                WpfTestHost.Show(window, report);
                AssertNamed((DataGrid)report.FindName("EndpointSummary"));

                var ruleData = new BatchFrequencyRuleDataView
                {
                    DataContext = new BatchFrequencyRuleDataModel(Report().EndpointReportData[0].RuleReportData[0])
                };
                WpfTestHost.Show(window, ruleData);
                Assert.Contains(BatchFrequencyRule.DisplayName, AssertNamed(Descendants(ruleData).OfType<DataGrid>().Single()));

                var analysis = new NetworkTraceAnalyzerModel();
                analysis.NumericStatsLists.Add(new NetworkTraceAnalyzerResultsModel
                {
                    Topic = "Packets sent by source",
                    Values = new[] { new NetworkTraceAnalyzerResultsDataModel { Name = "192.168.1.20", Value = 12 } }
                });
                analysis.NumericStats.Add(new NetworkTraceAnalyzerResultsDataModel { Name = "Packets over the MTU", Value = 3 });
                analysis.NumericStats.Add(new NetworkTraceAnalyzerResultsDataModel { Name = "Duplicate packets", Value = 0 });
                bool newLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
                    ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
                    window.Resources = look;
                    var network = new NetworkTraceAnalysisView { DataContext = new { AnalysisData = analysis } };
                    WpfTestHost.Show(window, network);
                    Assert.StartsWith(
                        "Packets sent by source", AssertNamed(Descendants(network).OfType<HistogramView>().Single().Rows));
                    // Info checks are good news, so the new look gives their counts the success colors.
                    foreach (var (check, role) in new[] { ("Packets over the MTU", "Error"), ("Duplicate packets", "Success") })
                    {
                        ContentControl count = CheckCount(network, check);
                        Assert.Same(count.FindResource($"{role}SoftBrush"), count.Background);
                        Assert.Same(count.FindResource($"{role}TextBrush"), count.Foreground);
                    }

                    // The original look keeps its table, named after the list.
                    LookState.Current.IsNewLook = false;
                    WpfTestHost.Pump();
                    Assert.Equal("Packets sent by source", AssertNamed(Descendants(network).OfType<DataGrid>().Single()));
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                }
            });
        }

        private static string AssertNamed(UIElement element)
        {
            string name = UIElementAutomationPeer.CreatePeerForElement(element).GetName();
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.DoesNotContain("NO_IMPL_", name);
            return name;
        }

        // The new look shows a rule's values rounded, with their units, and the whole value in the cell's tooltip when it
        // rounds it; the original look shows them as the analysis wrote them.
        [Fact]
        public void RuleData_ShowsValuesRoundedWithTheirUnits_InTheNewLook()
        {
            _application.Run(window =>
            {
                Localization.LoadLanguage("en-us");
                var burst = new RuleReportData { Name = BurstDetectionRule.DisplayName };
                burst.ResultData.Add(BurstDetectionRule.AvgCallsPerSecDataKey, "0.04574146921599122");
                burst.ResultData.Add(BurstDetectionRule.StdDeviationDataKey, Localization.GetLocalizedString("LTA_BURST_CALLS_NOTAPPLICABLE"));
                burst.ResultData.Add(BurstDetectionRule.BurstSizeDataKey, "3");
                burst.ResultData.Add(BurstDetectionRule.BurstWindowDataKey, "2000");
                burst.ResultData.Add(BurstDetectionRule.TotalBurstsDataKey, "1");
                var view = new BurstDetectionRuleDataView { DataContext = new BurstDetectionRuleDataModel(burst) };
                bool newLook = LookState.Current.IsNewLook;
                CultureInfo culture = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                    LookState.Current.IsNewLook = true;
                    WpfTestHost.Show(window, view);
                    TextBlock[] cells = Descendants(view).OfType<DataGridCell>()
                        .Select(cell => Descendants(cell).OfType<TextBlock>().First()).ToArray();
                    Assert.Equal(new[] { "0.0457 calls/s", "N/A", "3", "2,000 ms", "1" }, cells.Select(cell => cell.Text));
                    Assert.Equal("0.04574146921599122 calls/s", cells[0].ToolTip);
                    Assert.Null(cells[3].ToolTip);

                    LookState.Current.IsNewLook = false;
                    WpfTestHost.Pump();
                    Assert.Equal(new[] { "0.04574146921599122", "N/A", "3", "2000", "1" }, cells.Select(cell => cell.Text));
                    Assert.Null(cells[0].ToolTip);
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                    CultureInfo.CurrentCulture = culture;
                }
            });
        }

        // Values below 1 keep three significant digits, so a value that isn't 0 never shows as 0.
        [Theory]
        [InlineData("0.25", AnalysisValueUnit.Share, "25%", null)]
        [InlineData("0.012345", AnalysisValueUnit.Share, "1.23%", "1.2345%")]
        [InlineData("0.0002", AnalysisValueUnit.Share, "0.02%", null)]
        [InlineData("12.345", AnalysisValueUnit.CallsPerSecond, "12.3 calls/s", "12.345 calls/s")]
        [InlineData("0.0004", AnalysisValueUnit.CallsPerSecond, "0.0004 calls/s", null)]
        [InlineData("0.00045749", AnalysisValueUnit.CallsPerSecond, "0.000457 calls/s", "0.00045749 calls/s")]
        [InlineData("1E-20", AnalysisValueUnit.CallsPerSecond, "1E-20 calls/s", null)]
        [InlineData("1234.56", AnalysisValueUnit.Milliseconds, "1,235 ms", "1234.56 ms")]
        [InlineData("0.4", AnalysisValueUnit.Milliseconds, "0.4 ms", null)]
        [InlineData("1234", AnalysisValueUnit.Count, "1,234", null)]
        [InlineData("NaN", AnalysisValueUnit.Share, "NaN", null)]
        public void RuleValues_AreRoundedToTheirUnit(string raw, AnalysisValueUnit unit, string text, string full)
        {
            Localization.LoadLanguage("en-us");
            Assert.Equal(text, AnalysisValueFormat.Text(raw, unit, CultureInfo.GetCultureInfo("en-US"), out string whole));
            Assert.Equal(full, whole);
        }

        // Names the new look shows in title case, such as the report's DETAILS and a column's TIMESTAMP, keep their
        // English letters in every culture: Turkish lowers an I to a dotless ı.
        [Fact]
        public void TitleCasedNames_AreTheSameInTurkish()
        {
            _application.Run(window =>
            {
                Localization.LoadLanguage("en-us");
                bool newLook = LookState.Current.IsNewLook;
                CultureInfo culture = CultureInfo.CurrentCulture;
                CultureInfo uiCulture = CultureInfo.CurrentUICulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");
                    LookState.Current.IsNewLook = true;
                    var grid = new DataGrid();
                    var column = new DataGridTextColumn { Header = "TIMESTAMP", SortMemberPath = "Timestamp" };
                    grid.Columns.Add(column);
                    var menu = new ContextMenu();

                    Assert.Equal("Details", new PerEndpointReportView().DetailsLabel.Text);
                    Assert.Equal("Timestamp", ColumnSummary.Title(column));
                    Assert.True(DataGridSortMenu.AddSortItems(grid, menu));
                    Assert.Equal("Timestamp", ((MenuItem)((MenuItem)menu.Items[0]).Items[0]).Header);
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                    CultureInfo.CurrentCulture = culture;
                    CultureInfo.CurrentUICulture = uiCulture;
                }
            });
        }

        // The count of the network analysis's check named CHECK, in the new look.
        private static ContentControl CheckCount(NetworkTraceAnalysisView view, string check)
        {
            var checks = (ItemsControl)view.FindName("Checks");
            object item = checks.Items.Cast<NetworkTraceAnalyzerResultsDataModel>().Single(stat => stat.Name == check);
            var presenter = (ContentPresenter)checks.ItemContainerGenerator.ContainerFromItem(item);
            return (ContentControl)presenter.ContentTemplate.FindName("Count", presenter);
        }

        // One endpoint: Batch Frequency found 3 errors, one with a call, and Repeated Calls 1 warning.
        private static PerEndpointReportDocument Report()
        {
            Localization.LoadLanguage("en-us");
            var endpoint = new EndpointReportData
            {
                UriService = "sessiondirectory.xboxlive.com",
                Kind = EndpointKind.Captured,
                ActionableHost = "sessiondirectory.xboxlive.com"
            };
            var batch = new RuleReportData { Name = BatchFrequencyRule.DisplayName, Description = "Batch calls" };
            batch.Metadata.Errors = 3;
            foreach (string key in new[]
            {
                BatchFrequencyRule.TotalBatchCallsDataKey, BatchFrequencyRule.AllowedTimeBetweenCallsDataKey,
                BatchFrequencyRule.TimesExceededDataKey, BatchFrequencyRule.PotentialReducedCallCountDataKey
            })
            {
                batch.ResultData.Add(key, "3");
            }
            var violation = new RuleViolationData
            {
                Level = Localization.GetLocalizedString("LTA_VIOLATION_LEVEL_ERROR"),
                Summary = "Batch calls close together"
            };
            violation.CallData.Add(new ViolationCallData { Id = 42, UriMethod = "GET https://sessiondirectory.xboxlive.com/" });
            batch.Violations.Add(violation);
            var repeated = new RuleReportData { Name = RepeatedCallsRule.DisplayName, Description = "Repeated calls" };
            repeated.Metadata.Warnings = 1;
            foreach (string key in new[]
                { RepeatedCallsRule.TotalCallsDataKey, RepeatedCallsRule.DuplicatesDataKey, RepeatedCallsRule.PercentageDataKey })
            {
                repeated.ResultData.Add(key, "1");
            }
            endpoint.RuleReportData.Add(batch);
            endpoint.RuleReportData.Add(repeated);
            var document = new PerEndpointReportDocument();
            document.EndpointReportData.Add(endpoint);
            return document;
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject source)
        {
            yield return source;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(source); index++)
            {
                foreach (DependencyObject child in Descendants(VisualTreeHelper.GetChild(source, index)))
                {
                    yield return child;
                }
            }
        }
    }
}
