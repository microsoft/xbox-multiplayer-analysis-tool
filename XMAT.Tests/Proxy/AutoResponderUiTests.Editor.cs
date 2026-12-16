// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Proxy
{
    // The AutoResponder tab's editor: what it announces, which rules its keys and switches change, and its looks.
    public partial class AutoResponderUiTests
    {
        [Fact]
        public void TestResultsAndNotices_AreAnnouncedEachTime_AlsoWhenTheyRepeat()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.Add(Rule("/a"));
                AutoResponderView view = Show(window, rules);
                var result = Find<TextBlock>(view, "TestResultText");
                var notice = Find<TextBlock>(view, "NoticeText");
                Find<TextBox>(view, "TestUrlBox").Text = "https://example.com/a";
                Find<TextBox>(view, "DelayBox").Text = "soon";
                var announced = new List<UIElement>();
                void Record(UIElement element)
                {
                    if (element == result || element == notice)
                    {
                        announced.Add(element);
                    }
                }

                LiveRegion.Announced += Record;
                try
                {
                    for (int i = 0; i < 2; i++)
                    {
                        WpfTestHost.Complete(view.TestAsync(), Patience);
                        WpfTestHost.Pump();
                        Assert.Equal("Rule 1 answers: Respond 200 for GET exactly https://example.com/a.", result.Text);
                    }

                    for (int i = 0; i < 2; i++)
                    {
                        Click(view, "AddButton");
                        WpfTestHost.Pump();
                        Assert.Equal("Response status and delay must be whole numbers.", notice.Text);
                    }

                    Assert.Equal(new UIElement[] { result, result, notice, notice }, announced);
                    Assert.Single(rules.Items);
                }
                finally
                {
                    LiveRegion.Announced -= Record;
                }
            });
        }

        // A rule Ctrl+Up or Ctrl+Down left focused but unselected is selected alone first; others stay as they were.
        [Fact]
        public void Space_OnAFocusedRuleThatIsNotSelected_SelectsItAloneAndTurnsItOff()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.AddRange(new[] { Rule("/a"), Rule("/b"), Rule("/c") });
                AutoResponderView view = Show(window, rules);
                var list = Find<ListBox>(view, "RuleList");
                Guid[] ids = rules.Items.Select(rule => rule.Id).ToArray();
                list.SelectedItem = rules.Items[0];
                Assert.True(Container(list, rules.Items[0]).Focus());
                WpfTestHost.Pump();
                Assert.False(view.HandleRuleKey(Key.Down, ModifierKeys.Control));
                Assert.Equal(new[] { ids[0] }, SelectedIds(list));

                Assert.True(Container(list, rules.Items[2]).Focus());
                WpfTestHost.Pump();
                Assert.Equal(new[] { ids[0] }, SelectedIds(list));
                Assert.Equal(ids[2], FocusedRule().Id);
                Assert.True(Press(Key.Space));
                Assert.Equal(new[] { ids[2] }, SelectedIds(list));
                Assert.Equal(new[] { true, true, false }, rules.Items.Select(rule => rule.Enabled));
                Assert.Equal(ids[2], FocusedRule().Id);
            });
        }

        // Removed by another thread before the list shows it: the switch says so and shows the rule's state again.
        [Fact]
        public void RuleSwitch_OfARuleThatNoLongerExists_SaysSoAndStaysBound()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.AddRange(new[] { Rule("/kept"), Rule("/removed") });
                AutoResponderView view = Show(window, rules);
                var list = Find<ListBox>(view, "RuleList");
                AutoResponderRule removed = rules.Items[1];
                CheckBox box = Switch(list, removed);
                Task.Run(() => rules.RemoveRange(new[] { removed })).Wait();
                Assert.Contains(removed, list.Items.OfType<AutoResponderRule>());

                // A mouse click, without letting the list show the removal first.
                MethodInfo click = typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(click);
                click.Invoke(box, null);
                Assert.True(box.IsChecked);
                Assert.Equal("A selected rule no longer exists.", Find<TextBlock>(view, "NoticeText").Text);
                Assert.True(BindingOperations.IsDataBound(box, ToggleButton.IsCheckedProperty));

                box.DataContext = Rule("/off", enabled: false);
                WpfTestHost.Pump();
                Assert.False(box.IsChecked);
                Assert.Equal(new[] { "https://example.com/kept" }, rules.Items.Select(rule => rule.Pattern));
            });
        }

        // Also when the rules change it (Load, the command line) and after the view shows another capture's rules.
        [Fact]
        public void UnmatchedRequestSwitch_FollowsAndChangesTheRulesThatTheViewShows()
        {
            application.Run(window =>
            {
                var first = new AutoResponderRules();
                AutoResponderView view = Show(window, first);
                var box = Find<CheckBox>(view, "LocalNotFoundBox");
                Assert.False(box.IsChecked);
                first.LocalNotFound = true;
                WpfTestHost.Pump();
                Assert.True(box.IsChecked);
                ClickSwitch(box);
                Assert.False(first.LocalNotFound);

                var second = new AutoResponderRules { LocalNotFound = true };
                view.Rules = second;
                WpfTestHost.Pump();
                Assert.True(box.IsChecked);
                Toggle(box);
                Assert.False(second.LocalNotFound);
                first.LocalNotFound = true;
                WpfTestHost.Pump();
                Assert.False(box.IsChecked);
                Assert.False(second.LocalNotFound);
            });
        }

        // Headers and body take the look's code font, following its changes; the heading takes the section title style.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Editor_TakesItsCodeFontAndHeadingStyleFromTheLook(bool newLook)
        {
            application.Run(window =>
            {
                ResourceDictionary look = ThemeManager.CreateLook(newLook);
                ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                Assert.True(look.Contains("CodeFontFamily"));
                Assert.True(look.Contains("SectionTitleStyle"));
                window.Resources.MergedDictionaries.Add(look);
                AutoResponderView view = Show(window, new AutoResponderRules());
                TextBox[] boxes = { Find<TextBox>(view, "HeadersBox"), Find<TextBox>(view, "BodyBox") };
                Assert.All(boxes, box => Assert.Equal("Consolas", box.FontFamily.Source));
                Assert.Same(look["SectionTitleStyle"], Find<TextBlock>(view, "TestHeading").Style);

                window.Resources["CodeFontFamily"] = new FontFamily("Courier New");
                WpfTestHost.Pump();
                Assert.All(boxes, box => Assert.Equal("Courier New", box.FontFamily.Source));
            });
        }
    }
}
