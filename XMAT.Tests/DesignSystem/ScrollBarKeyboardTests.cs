// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace XMAT.Tests.DesignSystem
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ScrollBarKeyboardTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public ScrollBarKeyboardTests(CaptureUiApplicationFixture application) =>
            _application = application;

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PageAreas_AreNotTabStops_AndMousePagingStillWorks(bool newLook)
        {
            _application.Run(window =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    window.Resources = look;
                    var before = new Button { Content = "Before" };
                    var after = new Button { Content = "After" };
                    var content = new Border { Width = 1000, Height = 1000 };
                    var scroller = new ScrollViewer
                    {
                        Width = 300,
                        Height = 180,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Visible,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                        Content = content,
                    };
                    window.Content = new StackPanel
                    {
                        Children = { before, scroller, after },
                    };
                    window.Show();
                    WpfTestHost.Pump();

                    RepeatButton[] pageButtons = Descendants(scroller)
                        .OfType<RepeatButton>()
                        .Where(button => button.Command is RoutedCommand command &&
                            command.Name.StartsWith("Page", StringComparison.Ordinal))
                        .ToArray();
                    Assert.Equal(4, pageButtons.Length);
                    Assert.All(
                        pageButtons,
                        button =>
                        {
                            Assert.Equal((false, false), (button.Focusable, button.IsTabStop));
                            Assert.True(button.IsHitTestVisible);
                        });
                    Thumb[] thumbs = Descendants(scroller).OfType<Thumb>().ToArray();
                    Assert.Equal(2, thumbs.Length);
                    Assert.All(thumbs, thumb =>
                        Assert.True(thumb.IsHitTestVisible && thumb.ActualWidth > 0 && thumb.ActualHeight > 0));

                    RepeatButton down = Assert.Single(
                        pageButtons,
                        button => button.Command == ScrollBar.PageDownCommand);
                    RepeatButton right = Assert.Single(
                        pageButtons,
                        button => button.Command == ScrollBar.PageRightCommand);
                    Assert.IsAssignableFrom<IInvokeProvider>(
                        new RepeatButtonAutomationPeer(down)
                            .GetPattern(PatternInterface.Invoke)).Invoke();
                    Assert.IsAssignableFrom<IInvokeProvider>(
                        new RepeatButtonAutomationPeer(right)
                            .GetPattern(PatternInterface.Invoke)).Invoke();
                    WpfTestHost.Pump();
                    Assert.True(scroller.VerticalOffset > 0);
                    Assert.True(scroller.HorizontalOffset > 0);

                    scroller.ScrollToEnd();
                    scroller.ScrollToRightEnd();
                    WpfTestHost.Pump();
                    Assert.All(
                        pageButtons,
                        button => Assert.Equal((false, false), (button.Focusable, button.IsTabStop)));
                    Assert.All(thumbs, thumb =>
                        Assert.True(thumb.IsHitTestVisible && thumb.ActualWidth > 0 && thumb.ActualHeight > 0));

                    Assert.True(before.Focus());
                    Assert.True(before.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                    Assert.Same(after, Keyboard.FocusedElement);
                }
                finally
                {
                    LookState.Current.IsNewLook = previousLook;
                    window.Content = null;
                }
            });
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                yield return child;
                foreach (DependencyObject descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }
    }
}
