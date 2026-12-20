// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using XMAT.DataAbstractionLayer;
using XMAT.NetworkTrace;
using XMAT.SharedInterfaces;
using XMAT.Tests.HeadlessParity;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using Path = System.Windows.Shapes.Path;

namespace XMAT.Tests.DesignSystem
{
    // Every state XMAT shows has a meaning (XMAT/Logic/StatusMeanings.cs), and the meaning, not the state, sets how it
    // shows: in a table a problem's or a warning's status cell takes color and its row a faint wash, the status stays in
    // view, and the charts color each status class alike (docs/design-system.md).
    [Collection(CaptureUiApplicationCollection.Name)]
    public class StatusMeaningTests
    {
        private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        private static readonly Regex DynamicReference = new(@"^\{DynamicResource\s+(\w+)\s*\}$", RegexOptions.CultureInvariant);

        private readonly CaptureUiApplicationFixture _application;

        public StatusMeaningTests(CaptureUiApplicationFixture application) => _application = application;

        // A state added without a meaning throws, citing STATUS-1, wherever a view asks for it.
        [Fact]
        public void EveryState_HasAMeaning()
        {
            var missing = new List<string>();
            Check<TrafficStatusClass>(status => StatusMeanings.Of(status));
            Check<TrafficStatusClass>(status => StatusMeanings.ChartFill(status));
            Check<DeviceStatusEnum>(state => StatusMeanings.Of(state));
            Check<ProxyConfigurationState>(state => StatusMeanings.Of(state));
            Check<ProxyState>(state => StatusMeanings.Of(state));
            Check<ResponseProgress>(progress => StatusMeanings.Of(progress));
            Check<ResponseInterventionKind>(intervention => StatusMeanings.Of(intervention));
            Assert.True(missing.Count == 0, string.Join(Environment.NewLine, missing));

            void Check<T>(Func<T, object> meaning) where T : struct, Enum
            {
                foreach (T value in Enum.GetValues<T>())
                {
                    try
                    {
                        meaning(value);
                    }
                    catch (ArgumentOutOfRangeException exception)
                    {
                        missing.Add(exception.Message);
                    }
                }
            }
        }

        // In the new look, a problem's or a warning's status takes its color and icon, its row a faint wash of that color,
        // and the row's text stays body text. The original look colors the whole row's text, as it always has, and shows
        // the status as its other cells.
        [Fact]
        public void Table_WashesAProblemOrWarningRowAndColorsItsStatusCell()
        {
            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    foreach (bool newLook in new[] { true, false })
                    {
                        Color Of(string key) => ((SolidColorBrush)window.FindResource(key)).Color;
                        foreach (var (model, row, status, code) in ShowTable(window, newLook, "200", "429", "503", string.Empty))
                        {
                            Color rowText = ((SolidColorBrush)row.Foreground).Color;
                            Color codeText = ((SolidColorBrush)code.Foreground).Color;
                            string shown = model.Status.Length == 0 ? "no-status" : model.Status;
                            var grid = (DataGrid)ItemsControl.ItemsControlFromItemContainer(row);
                            if (newLook)
                            {
                                (string brush, bool icon, string wash) expected = StatusMeanings.OfHttpStatus(model.Status) switch
                                {
                                    StatusMeaning.Problem => ("ErrorTextBrush", true, "ProblemRowBrush"),
                                    StatusMeaning.Attention => ("WarningTextBrush", true, "AttentionRowBrush"),
                                    _ => ("TextPrimaryBrush", false, null),
                                };
                                var icon = (Path)status.Template.FindName("Icon", status);
                                Assert.True(rowText == Of("TextPrimaryBrush"),
                                    $"STATUS-2: the row of a {shown} request is in color; only its status cell may be.");
                                Assert.True(codeText == Of(expected.brush),
                                    $"STATUS-2: a {shown} status isn't in {expected.brush}.");
                                Assert.True((icon.Visibility == Visibility.Visible) == expected.icon,
                                    $"STATUS-2: a {shown} status {(expected.icon ? "has no" : "has an")} icon.");
                                object background = expected.wash == null ? grid.RowBackground : window.FindResource(expected.wash);
                                Assert.True(ReferenceEquals(background, row.Background),
                                    $"STATUS-2: the row of a {shown} request isn't on {expected.wash ?? "the table's row background"}.");
                            }
                            else
                            {
                                string expected = model.Status switch
                                {
                                    "" => "CapturePendingForegroundBrush",
                                    "429" or "503" => "ErrorTextBrush",
                                    _ => "TextPrimaryBrush",
                                };
                                Assert.Equal(Of(expected), rowText);
                                Assert.Equal(rowText, codeText);
                                Assert.Same(DataGridTextColumn.DefaultElementStyle, code.Style);
                                Assert.True(DependencyPropertyHelper.GetValueSource(row, Control.BackgroundProperty).BaseValueSource
                                    != BaseValueSource.StyleTrigger, $"The original look washes the row of a {shown} request.");
                            }
                        }

                        window.Content = null;
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // A response still streaming is work under way, whatever its code. In the new look its status cell says
        // Streaming in secondary text, without an icon, and shows the code once the response ends. The original look
        // keeps the code, and shows the row as pending (CaptureConnectionViewTests). Screen readers hear both.
        [Fact]
        public void StreamingResponse_SaysStreamingInSecondaryText_UntilItEnds()
        {
            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    foreach (bool newLook in new[] { true, false })
                    {
                        LookState.Current.IsNewLook = newLook;
                        ResourceDictionary resources = ThemeManager.CreateLook(newLook);
                        ThemeManager.LoadTheme(resources, "Light", newLook, highContrast: false);
                        window.Resources = resources;
                        Color Of(string key) => ((SolidColorBrush)window.FindResource(key)).Color;
                        foreach (string code in new[] { "200", "503" })
                        {
                            var cell = new StatusText { Status = code, IsStreaming = true };
                            WpfTestHost.Show(window, cell);
                            TextBlock text = DesignSystemWindowTests.Descendants(cell).OfType<TextBlock>().Single();
                            Assert.True(cell.Meaning == StatusMeaning.Working,
                                $"STATUS-1: a {code} response still streaming means {cell.Meaning}, not Working.");
                            Assert.Equal($"{code}, still streaming", cell.SpokenText);
                            if (newLook)
                            {
                                var icon = (Path)cell.Template.FindName("Icon", cell);
                                Assert.True(text.Text == "Streaming" && ((SolidColorBrush)text.Foreground).Color == Of("TextSecondaryBrush"),
                                    $"STATUS-1: a {code} response still streaming shows \"{text.Text}\", not Streaming in secondary text.");
                                Assert.True(icon.Visibility != Visibility.Visible,
                                    $"STATUS-1: a {code} response still streaming has an icon.");
                            }
                            else
                            {
                                Assert.Equal(code, text.Text);
                            }

                            cell.IsStreaming = false;
                            WpfTestHost.Pump();
                            Assert.Equal(code, text.Text);
                            Assert.Equal(StatusMeanings.OfHttpStatus(code), cell.Meaning);
                            window.Content = null;
                        }
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // In the new look every row keeps the icon's space, so a code starts in the same place whether or not its row
        // shows the icon. The original look has no icons, and its codes line up too.
        [Fact]
        public void Table_LinesUpEveryStatusCode()
        {
            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    foreach (bool newLook in new[] { true, false })
                    {
                        var codes = ShowTable(window, newLook, "200", "503", "302", "429")
                            .Select(shown => (shown.Model.Status, X: shown.Code.TranslatePoint(new Point(), shown.Row).X))
                            .ToList();
                        foreach (var (status, x) in codes.Skip(1))
                        {
                            Assert.True(Math.Abs(x - codes[0].X) < 0.5,
                                $"STATUS-4: in the {(newLook ? "new" : "original")} look a {status} status's code starts " +
                                $"{x:0.#}px into its row and a {codes[0].Status} status's {codes[0].X:0.#}px, so the codes " +
                                "don't line up.");
                        }

                        window.Content = null;
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // The new look's capture table keeps # and Status in place when it scrolls sideways, so a row scrolled across to
        // its path still says which request it is and how it went. The original look's table scrolls as it always has.
        [Fact]
        public void Table_KeepsNumberAndStatusInView()
        {
            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    foreach (bool newLook in new[] { true, false })
                    {
                        var (_, row, status, _) = ShowTable(window, newLook, "503").Single();
                        var grid = (DataGrid)ItemsControl.ItemsControlFromItemContainer(row);
                        string look = newLook ? "new" : "original";
                        int kept = newLook ? 2 : 0;
                        Assert.True(grid.FrozenColumnCount == kept,
                            $"STATUS-5: the {look} look's capture table keeps {grid.FrozenColumnCount} columns in place, not {kept}.");
                        if (newLook)
                        {
                            Assert.Equal(new object[] { "#", "STATUS" },
                                grid.Columns.Where(column => column.IsFrozen).OrderBy(column => column.DisplayIndex)
                                    .Select(column => column.Header));

                            // Narrow enough that the table scrolls sideways, then scrolled all the way across.
                            window.Width = 760;
                            WpfTestHost.Pump();
                            ScrollViewer scroller = DesignSystemWindowTests.Descendants(grid).OfType<ScrollViewer>().First();
                            Assert.True(scroller.ScrollableWidth > 0, "The table doesn't scroll sideways at this width.");
                            double before = status.TranslatePoint(new Point(), grid).X;
                            scroller.ScrollToHorizontalOffset(scroller.ScrollableWidth);
                            WpfTestHost.Pump();
                            Assert.True(Math.Abs(status.TranslatePoint(new Point(), grid).X - before) < 0.5,
                                "STATUS-5: the status moves out of view when the table scrolls sideways.");
                        }

                        window.Content = null;
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // The timeline takes its fills from StatusMeanings.ChartFill; the traffic overview and the column summaries name
        // theirs in their styles, which match it, and the column summaries sort statuses into the same classes.
        [Fact]
        public void Charts_ColorEachStatusClassTheSameWay()
        {
            var found = new List<string>();
            const string OverviewFile = "Styles/TrafficOverview.xaml";
            XDocument overview = Load(OverviewFile);
            var strip = new Dictionary<string, TrafficStatusClass>
            {
                ["SuccessBrush"] = TrafficStatusClass.Success,
                ["RedirectBrush"] = TrafficStatusClass.Redirect,
                ["ClientErrorBrush"] = TrafficStatusClass.ClientError,
                ["ServerErrorBrush"] = TrafficStatusClass.ServerError,
                ["NoStatusBrush"] = TrafficStatusClass.None,
            };
            foreach (XElement setter in overview.Descendants(Presentation + "Setter"))
            {
                if (strip.TryGetValue((string)setter.Attribute("Property") ?? string.Empty, out TrafficStatusClass status))
                {
                    Compare(OverviewFile, $"the strip's {status}", (string)setter.Attribute("Value"), status);
                }
            }

            XElement swatch = overview.Descendants(Presentation + "Border")
                .Single(border => (string)border.Attribute(Xaml + "Name") == "Swatch");
            Compare(OverviewFile, "the legend's Success", (string)swatch.Attribute("Background"), TrafficStatusClass.Success);
            foreach (XElement trigger in Triggers(overview, "{Binding StatusClass}"))
            {
                var status = Enum.Parse<TrafficStatusClass>((string)trigger.Attribute("Value"));
                Compare(OverviewFile, $"the legend's {status}", Background(trigger, "Swatch"), status);
            }

            const string DataVizFile = "Styles/DataViz.xaml";
            foreach (XElement trigger in Triggers(Load(DataVizFile), "{Binding Bar}"))
            {
                string bar = (string)trigger.Attribute("Value");
                if (bar == nameof(ColumnSummaryBar.Neutral))
                {
                    continue;
                }

                TrafficStatusClass status = bar == nameof(ColumnSummaryBar.NoStatus)
                    ? TrafficStatusClass.None
                    : Enum.Parse<TrafficStatusClass>(bar);
                Compare(DataVizFile, $"a column summary's {status} bar", Background(trigger, "Bar"), status);
            }

            foreach (string code in new[] { "200", "301", "404", "429", "503", "599", "100", string.Empty, "none" })
            {
                TrafficStatusClass status = TrafficSummary.ClassOf(code);
                string expected = status == TrafficStatusClass.None ? nameof(ColumnSummaryBar.NoStatus) : status.ToString();
                string bar = ColumnSummaryBars.ForHttpStatus(code).ToString();
                if (bar != expected)
                {
                    found.Add($"STATUS-3: a column summary puts \"{code}\" in its {bar} bar rather than {expected}, so " +
                        "it colors it unlike the other charts.");
                }
            }

            Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));

            void Compare(string file, string what, string value, TrafficStatusClass status)
            {
                string expected = StatusMeanings.ChartFill(status);
                Match key = DynamicReference.Match(value ?? string.Empty);
                if (!key.Success || key.Groups[1].Value != expected)
                {
                    found.Add($"STATUS-3: {file} colors {what} with {value}, not {{DynamicResource {expected}}} as " +
                        "StatusMeanings.ChartFill does.");
                }
            }
        }

        // A screen reader hears what a status means, since it doesn't see the color or the icon (COLOR-7).
        [Fact]
        public void StatusText_TellsScreenReadersWhatAProblemOrWarningMeans()
        {
            _application.Run(_ =>
            {
                Assert.Equal("503, problem", SpokenName("503"));
                Assert.Equal("429, needs attention", SpokenName("429"));
                Assert.Equal("200", SpokenName("200"));
                Assert.Equal(string.Empty, SpokenName(string.Empty));
            });

            static string SpokenName(string status) =>
                UIElementAutomationPeer.CreatePeerForElement(new StatusText { Status = status }).GetName();
        }

        // The code keeps the HTTP status's meaning, copy and sort; the label, tooltip and spoken text name the intervention
        // apart. None shows nothing; Unknown has no label but says so in its tooltip and help text. Every kind is covered.
        [Fact]
        public void StatusCell_LabelsWhatXmatDidInTheServersPlace_InBothLooks()
        {
            var rule = Guid.Parse("0c4f6a3e-5d2b-4e1a-9f00-a4a4a4a4a4a4");
            var requests = new (string Status, ResponseIntervention Intervention, string Spoken)[]
            {
                ("200", ResponseIntervention.ForAutoResponder(rule), "200; XMAT intervention: Mock"),
                ("503", ResponseIntervention.ForAutoResponder(rule), "503, problem; XMAT intervention: Mock"),
                ("404", ResponseIntervention.AutoResponderMiss, "404, needs attention; XMAT intervention: Unmatched"),
                ("502", ResponseIntervention.ProxyGenerated, "502, problem; XMAT intervention: Proxy"),
                (string.Empty, ResponseIntervention.ForAutoResponderDrop(rule), "XMAT intervention: Dropped"),
                (string.Empty, ResponseIntervention.ForAutoResponderReset(rule), "XMAT intervention: Reset"),
                ("403", new ResponseIntervention(ResponseInterventionKind.BreakpointAborted),
                    "403, needs attention; XMAT intervention: Aborted"),
                ("504", new ResponseIntervention(ResponseInterventionKind.BreakpointExpired), "504, problem; XMAT intervention: Expired"),
                ("503", new ResponseIntervention(ResponseInterventionKind.BreakpointLimit),
                    "503, problem; XMAT intervention: Pause limit"),
                (string.Empty, ResponseIntervention.BreakpointRevoked, "XMAT intervention: Revoked"),
                ("502", ResponseIntervention.ManagedReplayRefused, "502, problem; XMAT intervention: Refused"),
                ("200", ResponseIntervention.BreakpointEdited, "200; XMAT intervention: Edited"),
                ("200", ResponseIntervention.None, "200"),
                ("200", ResponseIntervention.Unknown, "200"),
            };
            Assert.Equal(
                Enum.GetValues<ResponseInterventionKind>().Order(),
                requests.Select(request => request.Intervention.Kind).Distinct().Order());

            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    foreach (bool newLook in new[] { true, false })
                    {
                        string look = newLook ? "new" : "original";
                        Color Of(string key) => ((SolidColorBrush)window.FindResource(key)).Color;
                        (DataGrid grid, IReadOnlyList<ProxyConnectionModel> models) = ShowRequests(
                            window, newLook, requests.Select(request => (request.Status, (ResponseIntervention?)request.Intervention)));
                        DataGridColumn column = grid.Columns.Single(candidate => Equals(candidate.Header, "STATUS"));
                        Assert.Equal("Status", column.SortMemberPath);
                        for (int index = 0; index < requests.Length; index++)
                        {
                            (DataGridRow _, StatusText status, TextBlock code) = StatusCell(grid, models[index]);
                            ResponseInterventionKind kind = requests[index].Intervention.Kind;
                            string expected = kind is ResponseInterventionKind.None or ResponseInterventionKind.Unknown
                                ? null
                                : InterventionText.Name(kind);
                            string description = kind == ResponseInterventionKind.None ? null : InterventionText.Description(kind);
                            TextBlock label = InterventionLabel(status);
                            AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(status);

                            Assert.True(label?.Text == expected,
                                $"In the {look} look, {kind} shows \"{label?.Text}\" beside its status, not \"{expected}\".");
                            Assert.Equal(requests[index].Status, code.Text);
                            Assert.Equal(requests[index].Spoken, peer.GetName());
                            Assert.Equal(description ?? string.Empty, peer.GetHelpText());
                            Assert.Equal(description, ((FrameworkElement)VisualTreeHelper.GetChild(status, 0)).ToolTip);
                            Assert.Equal(requests[index].Status, column.OnCopyingCellClipboardContent(models[index]));
                            Assert.False(status.Focusable || status.IsTabStop, $"The {look} look's status cell takes focus.");
                            Assert.DoesNotContain("NO_IMPL_", peer.GetName() + description);
                            Assert.DoesNotContain(rule.ToString(), peer.GetName() + description);
                            if (label == null)
                            {
                                // A cell without a label holds the code alone.
                                Assert.Single(DesignSystemWindowTests.Descendants(status).OfType<TextBlock>());
                            }
                            else
                            {
                                Color expectedColor = newLook ? Of("TextSecondaryBrush") : ((SolidColorBrush)code.Foreground).Color;
                                Assert.True(((SolidColorBrush)label.Foreground).Color == expectedColor,
                                    $"In the {look} look, the label of {kind} isn't routine text beside the code.");
                            }

                            if (newLook)
                            {
                                string brush = StatusMeanings.OfHttpStatus(requests[index].Status) switch
                                {
                                    StatusMeaning.Problem => "ErrorTextBrush",
                                    StatusMeaning.Attention => "WarningTextBrush",
                                    _ => "TextPrimaryBrush",
                                };
                                Assert.True(((SolidColorBrush)code.Foreground).Color == Of(brush),
                                    $"STATUS-2: beside {kind}, a {requests[index].Status} status isn't in {brush}.");
                            }
                        }

                        window.Content = null;
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // Tight: text at Windows' largest size (225%), the column as narrow as the new look allows or just wider than the
        // code in the original look. The label then shortens with an ellipsis, and its tooltip keeps the full text.
        [Fact]
        public void StatusCell_KeepsTheCodeWhole_AndShortensTheLabel_WhenTight()
        {
            ResponseIntervention?[] interventions = Enum.GetValues<ResponseInterventionKind>()
                .Where(kind => kind is not (ResponseInterventionKind.None or ResponseInterventionKind.Unknown))
                .Select(kind => (ResponseIntervention?)new ResponseIntervention(kind))
                .ToArray();
            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    foreach (bool newLook in new[] { true, false })
                    {
                        string look = newLook ? "new" : "original";
                        (DataGrid grid, IReadOnlyList<ProxyConnectionModel> models) = ShowRequests(
                            window, newLook, interventions.Select(intervention => ("503", intervention)));
                        foreach (ProxyConnectionModel model in models)
                        {
                            (DataGridRow row, StatusText status, TextBlock code) = StatusCell(grid, model);
                            TextBlock label = InterventionLabel(status);
                            DataGridCell cell = StatusColumnCell(row);
                            Assert.True(Whole(code, cell) && Whole(label, cell),
                                $"In the {look} look, the {cell.ActualWidth:0.#}px status column cuts \"{code.Text} {label.Text}\" " +
                                $"short: code {code.ActualWidth:0.#} of {TextWidth(code):0.#}px, label {label.ActualWidth:0.#} of " +
                                $"{TextWidth(label):0.#}px.");
                        }

                        DataGridColumn column = grid.Columns.Single(candidate => Equals(candidate.Header, "STATUS"));
                        grid.FontSize *= 2.25;
                        column.Width = new DataGridLength(newLook ? column.MinWidth : 64);
                        WpfTestHost.Pump();
                        foreach (ProxyConnectionModel model in models)
                        {
                            (DataGridRow row, StatusText status, TextBlock code) = StatusCell(grid, model);
                            TextBlock label = InterventionLabel(status);
                            DataGridCell cell = StatusColumnCell(row);
                            Assert.True(Whole(code, cell),
                                $"In the {look} look, a tight {cell.ActualWidth:0.#}px status column cuts the code {code.Text} " +
                                $"({code.ActualWidth:0.#} of {TextWidth(code):0.#}px) short beside \"{label.Text}\".");
                            var slot = (ContentPresenter)status.Template.FindName("Intervention", status);
                            Assert.True(slot.ClipToBounds && Inside(slot, cell) && slot.ActualWidth > 0,
                                $"In the {look} look, \"{label.Text}\" has no space or spills out of a tight status column.");
                            Assert.True(label.TextTrimming == TextTrimming.CharacterEllipsis && label.ActualWidth + 0.5 < TextWidth(label),
                                $"In the {look} look, \"{label.Text}\" ({label.ActualWidth:0.#} of {TextWidth(label):0.#}px) isn't " +
                                "shortened in a tight status column.");
                            Assert.Equal(status.InterventionDescription, ((FrameworkElement)VisualTreeHelper.GetChild(status, 0)).ToolTip);
                        }

                        window.Content = null;
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // STATUS-2 in high contrast: a selected cell is the system highlight, so the icon, code and label take its text
        // color. The label inherits that color from its presenter.
        [Fact]
        public void HighContrastSelection_RecolorsEveryColoredPartOfAStatus()
        {
            XDocument document = Load("Styles/Status.xaml");
            XElement template = document.Descendants(Presentation + "ControlTemplate")
                .Single(element => (string)element.Attribute("TargetType") == "local:StatusText");
            XElement trigger = template.Descendants(Presentation + "MultiDataTrigger").Single(candidate =>
            {
                string[] bindings = candidate.Descendants(Presentation + "Condition")
                    .Select(condition => (string)condition.Attribute("Binding")).ToArray();
                return bindings.Any(binding => binding.Contains("SystemParameters.HighContrast", StringComparison.Ordinal)) &&
                    bindings.Any(binding => binding.Contains("IsSelected", StringComparison.Ordinal));
            });
            string[] parts = template.Element(Presentation + "Grid").Elements()
                .Select(element => (string)element.Attribute(Xaml + "Name"))
                .Where(name => name != null)
                .ToArray();
            Assert.Equal(new[] { "Icon", "Code", "Intervention" }, parts);
            foreach (string part in parts)
            {
                Assert.True(
                    trigger.Elements(Presentation + "Setter").Any(setter =>
                        (string)setter.Attribute("TargetName") == part &&
                        ((string)setter.Attribute("Value")).Contains("SystemColors.HighlightTextBrushKey", StringComparison.Ordinal)),
                    $"STATUS-2: in high contrast, a selected row's {part} keeps its own color on the system highlight.");
            }

            XElement label = template.Descendants(Presentation + "DataTemplate").Single().Element(Presentation + "TextBlock");
            Assert.Null(label.Attribute("Foreground"));
        }

        private static XDocument Load(string file) => XDocument.Load(System.IO.Path.Combine(RepositoryPaths.Root, "XMAT", file));

        // Shows the capture table in a look, in the light theme, with a request for each status, and returns each
        // request's row, status cell and code.
        private static List<(ProxyConnectionModel Model, DataGridRow Row, StatusText Status, TextBlock Code)> ShowTable(
            Window window, bool newLook, params string[] statuses)
        {
            (DataGrid grid, IReadOnlyList<ProxyConnectionModel> models) =
                ShowRequests(window, newLook, statuses.Select(status => (status, (ResponseIntervention?)null)));
            var shown = new List<(ProxyConnectionModel, DataGridRow, StatusText, TextBlock)>();
            foreach (ProxyConnectionModel model in models)
            {
                (DataGridRow row, StatusText status, TextBlock code) = StatusCell(grid, model);
                shown.Add((model, row, status, code));
            }

            return shown;
        }

        // The capture table in a look and the light theme, with a request for each status and recorded intervention.
        private static (DataGrid Grid, IReadOnlyList<ProxyConnectionModel> Models) ShowRequests(
            Window window, bool newLook, IEnumerable<(string Status, ResponseIntervention? Intervention)> requests)
        {
            LookState.Current.IsNewLook = newLook;
            ResourceDictionary look = ThemeManager.CreateLook(newLook);
            ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
            window.Resources = look;

            var controller = new WebServiceDeviceCaptureController("Test device", DeviceType.Unknown, true);
            foreach ((string status, ResponseIntervention? intervention) in requests)
            {
                ProxyConnectionModel model = CaptureTimelineTestData.Create(controller.ProxyConnections.Count + 1, status: status);
                if (intervention is ResponseIntervention recorded)
                {
                    model.SetResponseCaptureDetails(string.Empty, 0, recorded);
                }

                controller.ProxyConnections.Add(model);
            }

            var view = new CaptureConnectionView { AutoScroll = false, DataContext = new Context(controller) };
            var grid = (DataGrid)view.FindName("ConnectionList");
            grid.IsSynchronizedWithCurrentItem = false;
            window.Width = 1200;
            window.Height = 720;
            WpfTestHost.Show(window, view);
            return (grid, controller.ProxyConnections.ToList());
        }

        private static (DataGridRow Row, StatusText Status, TextBlock Code) StatusCell(DataGrid grid, ProxyConnectionModel model)
        {
            grid.ScrollIntoView(model);
            WpfTestHost.Pump();
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(model);
            Assert.NotNull(row);
            StatusText status = DesignSystemWindowTests.Descendants(row).OfType<StatusText>().Single();
            return (row, status, (TextBlock)status.Template.FindName("Code", status));
        }

        private static DataGridCell StatusColumnCell(DataGridRow row) =>
            DesignSystemWindowTests.Descendants(row).OfType<DataGridCell>().Single(cell => Equals(cell.Column.Header, "STATUS"));

        // Null while none is shown.
        private static TextBlock InterventionLabel(StatusText status)
        {
            var presenter = (ContentPresenter)status.Template.FindName("Intervention", status);
            return presenter.Visibility == Visibility.Visible
                ? DesignSystemWindowTests.Descendants(presenter).OfType<TextBlock>().Single()
                : null;
        }

        private static bool Whole(TextBlock text, DataGridCell cell) => text.ActualWidth + 0.5 >= TextWidth(text) && Inside(text, cell);

        private static bool Inside(FrameworkElement element, DataGridCell cell) =>
            element.TransformToAncestor(cell).TransformBounds(new Rect(element.RenderSize)).Right <= cell.ActualWidth + 0.5;

        private static double TextWidth(TextBlock text) => new FormattedText(
            text.Text, CultureInfo.CurrentCulture, text.FlowDirection,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
            text.FontSize, text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace;

        private static IEnumerable<XElement> Triggers(XDocument document, string binding) =>
            document.Descendants(Presentation + "DataTrigger").Where(trigger => (string)trigger.Attribute("Binding") == binding);

        // The Background a trigger gives the element named TARGET.
        private static string Background(XElement trigger, string target) =>
            (string)trigger.Elements(Presentation + "Setter")
                .Single(setter => (string)setter.Attribute("TargetName") == target && (string)setter.Attribute("Property") == "Background")
                .Attribute("Value");

        private sealed class Context(IDeviceCaptureController controller) : ICaptureDeviceContext
        {
            public DeviceType DeviceType { get; set; } = DeviceType.Unknown;
            public CaptureType CaptureType => CaptureType.WebProxy;
            public string DeviceName => "Test device";
            public bool IsSelected { get; set; }
            public bool IsReadOnly { get; set; }
            public System.Drawing.Color DeviceColor { get; set; }
            public IDeviceCaptureController CaptureController => controller;
        }
    }
}
