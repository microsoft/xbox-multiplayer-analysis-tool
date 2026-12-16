// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using XMAT.DesignSystem;

namespace XMAT.Tests.DesignSystem
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ChoiceCardsStoryTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public ChoiceCardsStoryTests(CaptureUiApplicationFixture application) => _application = application;

        static ChoiceCardsStoryTests() => Localization.LoadLanguage("en-us");

        [Fact]
        public void RequestRouteExamples_CoverDirectProxyManagedEmptyAndStale()
        {
            _application.Run(window =>
            {
                window.Resources = StoryPreview.CreateLook();
                StoryPreview.Apply(
                    window.Resources,
                    "Light",
                    null,
                    comfortView: true,
                    windowsHighContrast: false,
                    textScale: 1);
                var story = new ChoiceCardsStory();
                WpfTestHost.Show(window, story);
                ChoiceCard[] routes = Descendants(story)
                    .OfType<ChoiceCard>()
                    .Where(card => card.GroupName?.StartsWith("StoryRoute", StringComparison.Ordinal) == true)
                    .ToArray();

                Assert.Equal(9, routes.Length);
                Assert.All(
                    routes,
                    card => Assert.Same(story.FindResource("CompactChoiceCardStyle"), card.Style));
                StackPanel[] groups = routes
                    .Select(card => Assert.IsType<StackPanel>(LogicalTreeHelper.GetParent(card)))
                    .Distinct()
                    .ToArray();
                Assert.Equal(3, groups.Length);
                Assert.Equal(new[] { 348d, 348d, 508d }, groups.Select(group => group.Width).Order().ToArray());
                Assert.All(groups, group => Assert.Equal(3, group.Children.OfType<ChoiceCard>().Count()));
                Assert.Contains(routes, card => card.Title == "Direct" && card.IsChecked == true);
                Assert.Equal(3, routes.Count(card => card.Title == "Direct"));
                Assert.Equal(3, routes.Count(card => card.Title == "Explicit proxy"));
                Assert.Contains(routes, card => card.Title == "Explicit proxy" &&
                    card.Content is System.Windows.Controls.TextBox box &&
                    AutomationProperties.GetName(box) == "Explicit proxy URL");
                Assert.Equal(3, routes.Count(card => card.Title == "Running XMAT capture"));
                Assert.Contains(
                    Descendants(story).OfType<System.Windows.Controls.ComboBoxItem>(),
                    item => Equals(item.Content, "Local test — http://127.0.0.1:8080"));
                Assert.Contains(
                    Descendants(story).OfType<System.Windows.Controls.ComboBoxItem>(),
                    item => Equals(item.Content, "No eligible running capture") && !item.IsEnabled);
                Assert.Contains(
                    Descendants(story).OfType<System.Windows.Controls.ComboBox>(),
                    box => Equals(
                        box.ToolTip,
                        Localization.GetLocalizedString(
                            "COMPOSER_ROUTE_PROMPT_LIMIT",
                            Localization.GetLocalizedString("COMPOSER_ROUTE_NO_ELIGIBLE"),
                            Localization.GetLocalizedString("COMPOSER_ROUTE_MANAGED_LIMIT"))));
                Assert.Contains(
                    Descendants(story).OfType<System.Windows.Controls.ComboBoxItem>(),
                    item => Equals(
                            item.Content,
                            "Local test — Unavailable: this capture run is no longer available.") &&
                        !item.IsEnabled);
            });
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            foreach (object value in LogicalTreeHelper.GetChildren(root))
            {
                if (value is not DependencyObject child)
                    continue;
                yield return child;
                foreach (DependencyObject descendant in Descendants(child))
                    yield return descendant;
            }
        }
    }
}
