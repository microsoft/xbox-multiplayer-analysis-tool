// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using XMAT.Tests.HeadlessParity;

namespace XMAT.Tests.DesignSystem
{
    // Views take the new look's spacing and type from the design tokens (docs/design-system.md, Spacing and type), so a
    // change to a token, such as Comfort view's tighter spacing, reaches every view. A margin or padding names a spacing
    // token with DynamicResource or, where the original look keeps its own value, with app:Look NewToken on an element,
    // or in a style with the original look's value in a setter and the new look's token in a trigger on IsNewLook. Zero
    // and negative alignment offsets are fine as numbers. A window takes its type size from the type ramp, which follows
    // the Windows text size setting, and code text takes the looks' code font. The allow-lists below only shrink.
    public class SpacingAndTypeTests
    {
        // Views that still give the new look margins or paddings as numbers, with how many. When you move values to
        // tokens, lower the view's count, and remove the view at 0. A view not listed may write none.
        private static readonly Dictionary<string, int> NumberSpacingAllowed = new(StringComparer.Ordinal)
        {
            ["Controls/AllCaptureDevicesTabControl.xaml"] = 2,
            ["Controls/CaptureAnalysisControl.xaml"] = 4,
            ["Controls/CheckBoxFilters.xaml"] = 2,
            ["Controls/ScriptEditorView.xaml"] = 10,
            ["Engines/CaptureAnalysis/ReportViews/AnalysisReportsView.xaml"] = 1,
            ["Engines/CaptureAnalysis/ReportViews/AnalysisResultsView.xaml"] = 1,
            ["Engines/CaptureAnalysis/ReportViews/CallRateView.xaml"] = 8,
            ["Engines/CaptureAnalysis/ReportViews/Controls/NetworkTraceAnalysisOptions.xaml"] = 3,
            ["Engines/CaptureAnalysis/ReportViews/Controls/PerEndpointRuleDetail.xaml"] = 1,
            ["Engines/CaptureAnalysis/ReportViews/NetworkTraceAnalysisView.xaml"] = 11,
            ["Engines/NetworkTrace/NetworkTraceCaptureView.xaml"] = 1,
            ["Engines/WebServiceProxy/Views/BlockListView.xaml"] = 4,
            ["Engines/WebServiceProxy/Views/BypassListView.xaml"] = 5,
            ["Engines/WebServiceProxy/Views/CaptureConnectionView.xaml"] = 19,
            ["Engines/WebServiceProxy/Views/CaptureOptionsFull.xaml"] = 4,
            ["Engines/WebServiceProxy/Views/CaptureTimelineView.xaml"] = 4,
            ["Engines/WebServiceProxy/Views/WebSocketMessagesView.xaml"] = 8,
            ["Engines/WebServiceProxy/Windows/HostListManagerWindow.xaml"] = 1,
            ["Engines/WebServiceProxy/Windows/SaveRequestWindow.xaml"] = 15,
            ["Windows/AddDeviceWindow.xaml"] = 3,
            ["Windows/CaptureAnalyzerWindow.xaml"] = 1,
            ["Windows/DisableDeviceOnCloseWindow.xaml"] = 4,
            ["Windows/MainWindow.xaml"] = 5,
            ["Windows/NewCaptureWindow.xaml"] = 7,
            ["Windows/PreferencesWindow.xaml"] = 3,
            ["Windows/WhatsNewWindow.xaml"] = 14,
        };

        // Windows that don't yet take their type size from the type ramp. Remove a window when it does.
        private static readonly string[] WindowsWithoutTypeRamp =
        {
            "Engines/WebServiceProxy/Windows/ProxyPortChangeWindow.xaml",
            "Engines/WebServiceProxy/Windows/SaveRequestWindow.xaml",
            "Engines/WebServiceProxy/Windows/SequenceRangeWindow.xaml",
            "Engines/WebServiceProxy/Windows/SourceAddressWindow.xaml",
            "Windows/AddDeviceWindow.xaml",
            "Windows/CaptureAnalyzerWindow.xaml",
            "Windows/ExportProgressWindow.xaml",
            "Windows/PreferencesWindow.xaml",
        };

        // Views that still name a code font, and how often, instead of CodeFontFamily; an unlisted view may name none.
        private static readonly Dictionary<string, int> CodeFontNamesAllowed = new(StringComparer.Ordinal)
        {
            ["Controls/ScriptEditorView.xaml"] = 3,
            ["Controls/SqlQueryEditorView.xaml"] = 1,
            ["Controls/SqlQueryResultsView.xaml"] = 3,
            ["Engines/NetworkTrace/NetworkTraceCaptureView.xaml"] = 1,
            ["Engines/WebServiceProxy/Views/BlockListView.xaml"] = 5,
            ["Engines/WebServiceProxy/Views/BypassListView.xaml"] = 5,
            ["Engines/WebServiceProxy/Views/WebSocketMessagesView.xaml"] = 2,
            ["Windows/AgentAccessWindow.xaml"] = 1,
        };

        // Monospaced families, which code and technical text use. Icon fonts, such as Segoe MDL2 Assets, aren't code fonts.
        private static readonly HashSet<string> CodeFonts = new(StringComparer.OrdinalIgnoreCase)
        {
            "Consolas", "Cascadia Code", "Cascadia Mono", "Courier New", "Lucida Console", "monospace",
        };

        private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        private static readonly Regex Look = new(@"^\{\s*\w+:Look\s", RegexOptions.CultureInvariant);
        private static readonly Regex NewValue = new(@"\bNew\s*=\s*(?:'(?<value>[^']*)'|(?<value>[^,}\s]+))", RegexOptions.CultureInvariant);
        private static readonly Regex NewTokenValue = new(@"\bNewToken\s*=\s*(?:'(?<value>[^']*)'|(?<value>[^,}\s]+))", RegexOptions.CultureInvariant);
        private static readonly Regex TypeRampSize = new(@"^\{DynamicResource\s+\w+FontSize\s*\}$", RegexOptions.CultureInvariant);
        private static readonly Regex CodeFontResource = new(
            @"^\{\s*(?<kind>DynamicResource|StaticResource)\s+(?:ResourceKey\s*=\s*)?CodeFontFamily\s*\}$",
            RegexOptions.CultureInvariant);

        [Fact]
        public void Views_TakeTheNewLooksSpacingFromTokens()
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach ((string file, XDocument document) in Views())
            {
                foreach ((XElement element, string property, string value) in Spacing(document))
                {
                    if (WritesANumberForTheNewLook(value))
                    {
                        counts[file] = counts.GetValueOrDefault(file) + 1;
                        if (!values.TryGetValue(file, out List<string> list))
                        {
                            values[file] = list = new List<string>();
                        }

                        list.Add($"line {((IXmlLineInfo)element).LineNumber}: {property}=\"{value}\"");
                    }
                }
            }

            var problems = new List<string>();
            foreach ((string file, int count) in counts)
            {
                int allowed = NumberSpacingAllowed.GetValueOrDefault(file);
                if (count > allowed)
                {
                    problems.Add($"{file} gives the new look {count} margins or paddings as numbers, and may give {allowed}. " +
                        "Name a spacing token: DynamicResource, or on an element app:Look NewToken where the original look " +
                        "keeps its own value. A setter can't take NewToken: give the style the original look's value and the " +
                        "new look the token in a trigger on IsNewLook. Its numbers: " + string.Join("; ", values[file]));
                }
                else if (count < allowed)
                {
                    problems.Add($"{file} now gives the new look {count} margins or paddings as numbers. Lower its count " +
                        $"in NumberSpacingAllowed to {count}.");
                }
            }

            foreach ((string file, int allowed) in NumberSpacingAllowed.Where(pair => !counts.ContainsKey(pair.Key)))
            {
                problems.Add($"{file} gives the new look no margins or paddings as numbers. Remove it from NumberSpacingAllowed.");
            }

            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        [Fact]
        public void NewTokens_NameSpacingTokensThatExist()
        {
            Dictionary<string, TokenKind> tokens = Tokens();
            var problems = new List<string>();
            int uses = 0;
            foreach ((string file, XDocument document) in Views())
            {
                foreach (XAttribute attribute in document.Descendants().Attributes())
                {
                    foreach (Match match in NewTokenValue.Matches(attribute.Value))
                    {
                        uses++;
                        string[] parts = match.Groups["value"].Value.Split(',').Select(part => part.Trim()).ToArray();
                        bool spacing = attribute.Name.LocalName is "Margin" or "Padding";
                        foreach (string part in parts)
                        {
                            string where = $"{file} line {((IXmlLineInfo)attribute.Parent).LineNumber}, NewToken='{match.Groups["value"].Value}'";
                            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                            {
                                if (number != 0)
                                {
                                    problems.Add($"{where}: {part} is a number. Name a step of the spacing scale.");
                                }
                            }
                            else if (!tokens.TryGetValue(part, out TokenKind kind))
                            {
                                problems.Add($"{where}: {part} isn't a spacing token in Styles/Spacing.xaml or Looks/NewLook.xaml.");
                            }
                            else if (parts.Length > 1 && kind != TokenKind.Step)
                            {
                                problems.Add($"{where}: a side can only be a step of the spacing scale, SpaceXS to SpaceXL, " +
                                    $"and {part} isn't one.");
                            }
                            else if (spacing && kind == TokenKind.Size)
                            {
                                problems.Add($"{where}: {part} is a size. A margin or padding takes a spacing token or a step " +
                                    "of the scale.");
                            }
                        }
                    }
                }
            }

            Assert.True(uses > 0, "No view uses NewToken.");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        [Fact]
        public void Windows_TakeTheirTypeSizeFromTheTypeRamp()
        {
            var without = new List<string>();
            foreach ((string file, XDocument document) in Views())
            {
                XElement root = document.Root;
                if (root.Name == Presentation + "Window" && !TypeRampSize.IsMatch((string)root.Attribute("FontSize") ?? ""))
                {
                    without.Add(file);
                }
            }

            string[] added = without.Except(WindowsWithoutTypeRamp, StringComparer.Ordinal).ToArray();
            string[] fixedWindows = WindowsWithoutTypeRamp.Except(without, StringComparer.Ordinal).ToArray();
            Assert.True(added.Length == 0,
                "These windows don't take their type size from the type ramp: " + string.Join(", ", added) +
                ". Give the window FontSize=\"{DynamicResource BaseFontSize}\".");
            Assert.True(fixedWindows.Length == 0,
                "These windows now take their type size from the type ramp. Remove them from WindowsWithoutTypeRamp: " +
                string.Join(", ", fixedWindows));
        }

        // By DynamicResource, so it follows the look; each look defines it once, and nothing else names a code font.
        [Fact]
        public void CodeText_TakesTheLooksCodeFont()
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var problems = new List<string>();
            int uses = 0;
            foreach ((string file, XDocument document) in Views())
            {
                foreach ((XElement element, string value) in FontFamilies(document))
                {
                    Match resource = CodeFontResource.Match(value.Trim());
                    if (resource.Success && resource.Groups["kind"].Value == "DynamicResource")
                    {
                        uses++;
                    }
                    else if (resource.Success)
                    {
                        problems.Add($"{file} line {((IXmlLineInfo)element).LineNumber} takes CodeFontFamily with " +
                            "StaticResource, so it keeps the font of the look it opened in. Use DynamicResource.");
                    }
                    else if (NamesACodeFont(value))
                    {
                        counts[file] = counts.GetValueOrDefault(file) + 1;
                    }
                }
            }

            foreach ((string file, int count) in counts)
            {
                int allowed = CodeFontNamesAllowed.GetValueOrDefault(file);
                if (count > allowed)
                {
                    problems.Add($"{file} names a code font {count} times, and may name one {allowed} times. Give the code " +
                        "text FontFamily=\"{DynamicResource CodeFontFamily}\".");
                }
                else if (count < allowed)
                {
                    problems.Add($"{file} now names a code font {count} times. Lower its count in CodeFontNamesAllowed to {count}.");
                }
            }

            foreach ((string file, int allowed) in CodeFontNamesAllowed.Where(pair => !counts.ContainsKey(pair.Key)))
            {
                problems.Add($"{file} names no code font. Remove it from CodeFontNamesAllowed.");
            }

            var definitions = new List<string>();
            foreach ((string file, XDocument document) in Foundation())
            {
                foreach ((XElement element, string value) in FontFamilies(document))
                {
                    string where = $"{file} line {((IXmlLineInfo)element).LineNumber}";
                    if (CodeFontResource.Match(value.Trim()) is { Success: true } resource &&
                        resource.Groups["kind"].Value == "StaticResource")
                    {
                        problems.Add($"{where} takes CodeFontFamily with StaticResource. Use DynamicResource.");
                    }
                    else if (NamesACodeFont(value) && element.Name == Presentation + "FontFamily" &&
                        (string)element.Attribute(Xaml + "Key") == "CodeFontFamily")
                    {
                        definitions.Add(file);
                    }
                    else if (NamesACodeFont(value))
                    {
                        problems.Add($"{where} names a code font. Only the looks' CodeFontFamily may.");
                    }
                }
            }

            Assert.True(uses > 0, "No view takes CodeFontFamily; the check no longer recognizes it.");
            Assert.Equal(new[] { "Looks/NewLook.xaml", "Looks/OriginalLook.xaml" }, definitions);
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        // The product's views and windows, as paths under XMAT. Styles, looks and themes define the tokens and the
        // components' own spacing, so they are left out.
        private static IEnumerable<(string File, XDocument Document)> Views() => ProductXaml(foundation: false);

        // What Views leaves out: the styles, looks and themes, App.xaml and StringResources.xaml.
        private static IEnumerable<(string File, XDocument Document)> Foundation() => ProductXaml(foundation: true);

        private static IEnumerable<(string File, XDocument Document)> ProductXaml(bool foundation)
        {
            string root = Path.Join(RepositoryPaths.Root, "XMAT");
            foreach (string path in Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                string first = relative.Split('/')[0];
                if (first is "bin" or "obj")
                {
                    continue;
                }

                bool inFoundation = first is "Styles" or "Looks" or "Themes" || relative is "App.xaml" or "StringResources.xaml";
                if (inFoundation == foundation)
                {
                    yield return (relative, XDocument.Load(path, LoadOptions.SetLineInfo));
                }
            }
        }

        // As attributes (FontFamily, TextElement.FontFamily), setter values, or defined or property-element FontFamily.
        private static IEnumerable<(XElement Element, string Value)> FontFamilies(XDocument document)
        {
            foreach (XElement element in document.Descendants())
            {
                foreach (XAttribute attribute in element.Attributes().Where(attribute =>
                    attribute.Name.Namespace == XNamespace.None &&
                    (attribute.Name.LocalName == "FontFamily" ||
                        attribute.Name.LocalName.EndsWith(".FontFamily", StringComparison.Ordinal))))
                {
                    yield return (element, attribute.Value);
                }

                if (element.Name == Presentation + "Setter" &&
                    ((string)element.Attribute("Property"))?.Split('.').Last() == "FontFamily" &&
                    element.Attribute("Value") is XAttribute setterValue)
                {
                    yield return (element, setterValue.Value);
                }
                else if ((element.Name == Presentation + "FontFamily" ||
                        element.Name.LocalName.EndsWith(".FontFamily", StringComparison.Ordinal)) &&
                    !element.HasElements)
                {
                    yield return (element, element.Value);
                }
            }
        }

        // Whether VALUE names a code font: alone, among fallbacks, or as a family in a font file (path#family).
        private static bool NamesACodeFont(string value) =>
            !value.TrimStart().StartsWith('{') &&
            value.Split(',').Any(name => CodeFonts.Contains(name.Split('#').Last().Trim()));

        // Margins and paddings, on elements and in setters. A style's setter that only the original look uses is left out.
        private static IEnumerable<(XElement Element, string Property, string Value)> Spacing(XDocument document)
        {
            foreach (XElement element in document.Descendants())
            {
                foreach (XAttribute attribute in element.Attributes().Where(attribute => attribute.Name.Namespace == XNamespace.None))
                {
                    if (attribute.Name.LocalName is "Margin" or "Padding")
                    {
                        yield return (element, attribute.Name.LocalName, attribute.Value);
                    }
                }

                string property = ((string)element.Attribute("Property"))?.Split('.').Last();
                if (element.Name == Presentation + "Setter" && property is "Margin" or "Padding" &&
                    element.Attribute("Value") is XAttribute setterValue && !OnlyTheOriginalLookUses(element, property))
                {
                    yield return (element, property, setterValue.Value);
                }
            }
        }

        // Whether only the original look uses SETTER: it is in a trigger for the original look, or it is one of its
        // style's own setters and a trigger for the new look sets PROPERTY instead.
        private static bool OnlyTheOriginalLookUses(XElement setter, string property)
        {
            XElement owner = setter.Parent;
            while (owner != null && owner.Name.LocalName.Contains('.'))
            {
                owner = owner.Parent;
            }

            if (owner != null && TestsTheLook(owner, out bool newLook))
            {
                return !newLook;
            }

            return owner?.Name == Presentation + "Style" && setter.Attribute("TargetName") == null &&
                owner.Elements(Presentation + "Style.Triggers").Elements()
                    .Any(trigger => TestsTheLook(trigger, out bool forNewLook) && forNewLook &&
                        trigger.Descendants(Presentation + "Setter").Any(other => other.Attribute("TargetName") == null &&
                            ((string)other.Attribute("Property"))?.Split('.').Last() == property));
        }

        // Whether TRIGGER is a DataTrigger on LookState's IsNewLook, and NEWLOOK whether it applies in the new look.
        private static bool TestsTheLook(XElement trigger, out bool newLook)
        {
            newLook = string.Equals((string)trigger.Attribute("Value"), "True", StringComparison.OrdinalIgnoreCase);
            return trigger.Name == Presentation + "DataTrigger" &&
                ((string)trigger.Attribute("Binding") ?? "").Contains("IsNewLook", StringComparison.Ordinal);
        }

        // Whether VALUE gives the new look a margin or padding with a positive number: a number in the text, or in
        // app:Look's New. Tokens, bindings and the original look's own values (app:Look's Original) don't count.
        private static bool WritesANumberForTheNewLook(string value)
        {
            string text = value.Trim();
            if (text.StartsWith('{'))
            {
                if (!Look.IsMatch(text))
                {
                    return false;
                }

                Match newValue = NewValue.Match(text);
                if (!newValue.Success)
                {
                    return false;
                }

                text = newValue.Groups["value"].Value;
            }

            return text.Split(',').Any(part =>
                double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && number > 0);
        }

        private enum TokenKind
        {
            Step,
            Size,
            Thickness
        }

        // The spacing tokens, by key: the scale's steps (SpaceXS to SpaceXL), sizes and thicknesses in
        // Styles/Spacing.xaml, and the new look's own in Looks/NewLook.xaml. The type ramp's font sizes and border
        // thicknesses aren't spacing.
        private static Dictionary<string, TokenKind> Tokens()
        {
            var tokens = new Dictionary<string, TokenKind>(StringComparer.Ordinal);
            foreach (string file in new[] { "Styles/Spacing.xaml", "Looks/NewLook.xaml" })
            {
                XDocument document = XDocument.Load(Path.Combine(RepositoryPaths.Root, "XMAT", file));
                foreach (XElement resource in document.Root.Elements())
                {
                    string key = (string)resource.Attribute(Xaml + "Key");
                    if (key == null || key.EndsWith("FontSize", StringComparison.Ordinal) || key.Contains("Border", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (resource.Name.LocalName == "Thickness")
                    {
                        tokens[key] = TokenKind.Thickness;
                    }
                    else if (resource.Name.LocalName == "Double")
                    {
                        tokens[key] = file == "Styles/Spacing.xaml" && key.StartsWith("Space", StringComparison.Ordinal)
                            ? TokenKind.Step
                            : TokenKind.Size;
                    }
                }
            }

            return tokens;
        }
    }
}
