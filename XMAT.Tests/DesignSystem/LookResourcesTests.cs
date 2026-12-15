// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;

namespace XMAT.Tests.DesignSystem
{
    // Each look's resources are a dictionary that merges the look's file, with the theme beside it, so a theme change
    // shows at once: WPF doesn't tell views when the merged dictionaries of a dictionary loaded from a file change.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class LookResourcesTests
    {
        private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        private readonly CaptureUiApplicationFixture _application;

        public LookResourcesTests(CaptureUiApplicationFixture application) => _application = application;

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ATheme_ChosenWhileTheLookIsShown_RecolorsItsViews(bool newLook)
        {
            _application.Run(window =>
            {
                ResourceDictionary look = ThemeManager.CreateLook(newLook);
                ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                window.Resources = look;
                var panel = new Border { Width = 40, Height = 40 };
                panel.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");
                WpfTestHost.Show(window, panel);
                Color light = ((SolidColorBrush)panel.Background).Color;

                ThemeManager.LoadTheme(look, "Dark", newLook, highContrast: false);
                WpfTestHost.Pump();
                Color dark = ((SolidColorBrush)panel.Background).Color;
                Assert.NotEqual(light, dark);
                Assert.Equal(((SolidColorBrush)look["SurfacePanelBrush"]).Color, dark);

                ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                WpfTestHost.Pump();
                Assert.Equal(light, ((SolidColorBrush)panel.Background).Color);
            });
        }

        // The theme a look's file declares goes too, so no theme is left to supply system colors that high contrast
        // leaves to Windows.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void HighContrast_LeavesNoOtherThemeBehind(bool newLook)
        {
            _application.Run(_ =>
            {
                ResourceDictionary look = ThemeManager.CreateLook(newLook);
                ThemeManager.LoadTheme(look, "Dark", newLook, highContrast: true);
                string Theme(ResourceDictionary dictionary) => dictionary.Source?.OriginalString ?? string.Empty;
                IEnumerable<ResourceDictionary> All(ResourceDictionary dictionary) =>
                    dictionary.MergedDictionaries.SelectMany(merged => All(merged).Prepend(merged));

                Assert.Equal(
                    new[] { "/HighContrastTheme.xaml" },
                    All(look).Select(Theme).Where(source => source.EndsWith("Theme.xaml", StringComparison.Ordinal))
                        .Select(source => source[source.LastIndexOf('/')..]));
                Assert.Null(look[SystemColors.WindowBrushKey]);
            });
        }

        [Fact]
        public void AppXaml_MergesTheNewLookRatherThanLoadingIt()
        {
            XDocument app = CaptureChromeTests.ProductMarkup("App.xaml");
            XElement resources = app.Root.Element(Presentation + "Application.Resources")
                .Element(Presentation + "ResourceDictionary");
            Assert.Null(resources.Attribute("Source"));
            Assert.Equal(
                new[] { "Looks/NewLook.xaml" },
                resources.Element(Presentation + "ResourceDictionary.MergedDictionaries").Elements()
                    .Select(dictionary => (string)dictionary.Attribute("Source")));
        }

        // A view both looks share gives the new look a token, one or the spacing scale side by side, and the original
        // look its own value. The token's value follows Comfort view, as DynamicResource does, and the look.
        [Fact]
        public void ATokenForTheNewLook_FollowsComfortViewAndTheLook()
        {
            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    ResourceDictionary look = NewLook();
                    window.Resources = look;
                    var panel = (StackPanel)XamlReader.Parse(
                        "<StackPanel " + Namespaces + ">" +
                        "<Border Margin=\"{app:Look NewToken=ButtonPadding, Original='1,2,3,4'}\"/>" +
                        "<Border Margin=\"{app:Look NewToken='0,SpaceM,0,SpaceXS', Original=5}\"/>" +
                        "</StackPanel>");
                    WpfTestHost.Show(window, panel);
                    var token = (Border)panel.Children[0];
                    var scale = (Border)panel.Children[1];
                    Assert.Equal(new Thickness(12, 5, 12, 5), token.Margin);
                    Assert.Equal(new Thickness(0, 12, 0, 4), scale.Margin);

                    ComfortView.Apply(look, on: false);
                    WpfTestHost.Pump();
                    Assert.Equal(new Thickness(8, 3, 8, 3), token.Margin);

                    LookState.Current.IsNewLook = false;
                    WpfTestHost.Pump();
                    Assert.Equal(new Thickness(1, 2, 3, 4), token.Margin);
                    Assert.Equal(new Thickness(5), scale.Margin);
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // In a template, each element the template creates finds the token itself.
        [Fact]
        public void ATokenInATemplate_ReachesEveryElementTheTemplateCreates()
        {
            _application.Run(window =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    window.Resources = NewLook();
                    var list = (ItemsControl)XamlReader.Parse(
                        "<ItemsControl " + Namespaces + "><ItemsControl.ItemTemplate><DataTemplate>" +
                        "<Border Tag=\"Item\" Padding=\"{app:Look NewToken=GroupGap, Original=1}\"/>" +
                        "</DataTemplate></ItemsControl.ItemTemplate></ItemsControl>");
                    list.ItemsSource = new[] { "First", "Second" };
                    WpfTestHost.Show(window, list);

                    Border[] items = DesignSystemWindowTests.Descendants(list).OfType<Border>()
                        .Where(border => Equals(border.Tag, "Item")).ToArray();
                    Assert.Equal(2, items.Length);
                    Assert.All(items, item => Assert.Equal(new Thickness(0, 0, 0, 16), item.Padding));
                }
                finally
                {
                    LookState.Current.IsNewLook = wasNewLook;
                }
            });
        }

        // A setter can't hold a token that each element finds, so the error says what a style does instead.
        [Fact]
        public void ATokenInASetter_SaysWhatAStyleDoesInstead()
        {
            _application.Run(_ =>
            {
                var error = Assert.Throws<XamlParseException>(() => XamlReader.Parse(
                    "<Style " + Namespaces + " TargetType='Border'>" +
                    "<Setter Property='Margin' Value=\"{app:Look NewToken=GroupGap, Original=1}\"/></Style>"));
                Assert.IsType<InvalidOperationException>(error.InnerException);
                Assert.Contains("DynamicResource", error.InnerException.Message);
            });
        }

        private const string Namespaces =
            "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
            "xmlns:app='clr-namespace:XMAT;assembly=XboxMultiplayerAnalysisTool'";

        private static ResourceDictionary NewLook()
        {
            ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
            ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
            return look;
        }
    }
}
