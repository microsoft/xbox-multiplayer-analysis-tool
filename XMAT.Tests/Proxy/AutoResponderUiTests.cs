// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Proxy
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public partial class AutoResponderUiTests(CaptureUiApplicationFixture application)
    {
        [Fact]
        public void PresetCanBeAddedEditedAndDisabled()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                var view = new AutoResponderView { Rules = rules };
                window.Content = view;
                window.Show();
                Find<ComboBox>(view, "ScenarioBox").SelectedIndex = 1;
                Find<TextBox>(view, "PatternBox").Text = "https://example.com/api/*";
                Click(view, "AddButton");
                AutoResponderRule added = Assert.Single(rules.Items);
                Assert.Equal(429, added.Status);
                Assert.Equal("Retry-After: 30\r\nContent-Type: application/json", added.HeadersText);

                Find<ListBox>(view, "RuleList").SelectedItem = added;
                Find<TextBox>(view, "StatusBox").Text = "503";
                Click(view, "UpdateButton");
                Assert.Equal(503, Assert.Single(rules.Items).Status);
                Assert.Equal(added.Id, Assert.Single(rules.Items).Id);
                Find<CheckBox>(view, "EnabledBox").IsChecked = false;
                Assert.Null(rules.Match("GET", new Uri("https://example.com/api/a")));
            });
        }

        [Fact]
        public void TerminalAction_StoresNoResponseAndDisablesResponseEditors()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                var view = new AutoResponderView { Rules = rules };
                window.Content = view;
                window.Show();
                Find<TextBox>(view, "PatternBox").Text = "https://example.test/no-reply";
                Find<ComboBox>(view, "ActionBox").SelectedIndex = 2;
                Assert.False(Find<TextBox>(view, "StatusBox").IsEnabled);
                Assert.False(Find<TextBox>(view, "BodyBox").IsEnabled);
                Click(view, "AddButton");

                AutoResponderRule rule = Assert.Single(rules.Items);
                Assert.Equal(AutoResponderAction.Reset, rule.Action);
                Assert.Equal(0, rule.Status);
                Assert.Empty(rule.BodyText);
                Assert.Empty(rule.HeadersText);
            });
        }

        [Fact]
        public void CapturedResponse_ExcludesConnectionNominatedHeaders()
        {
            application.Run(window =>
            {
                var capture = new ProxyConnectionModel(1, "200", DateTime.Now, TimeSpan.Zero,
                    "https", "example.com", "GET", "/", "GET / HTTP/1.1\r\n", Array.Empty<byte>(),
                    "HTTP/1.1 200 OK\r\nConnection: X-Private\r\nX-Private: hop\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\n",
                    new byte[] { 0, 255 }, "127.0.0.1");
                var view = new AutoResponderView { Rules = new AutoResponderRules(), SelectedCapture = capture };
                window.Content = view;
                window.Show();
                Click(view, "CapturedResponseButton");
                string headers = Find<TextBox>(view, "HeadersBox").Text;
                Assert.Contains("Content-Type: text/plain", headers);
                Assert.DoesNotContain("X-Private", headers);
                Assert.DoesNotContain("Content-Length", headers);
                Assert.Equal("AP8=", Find<TextBox>(view, "BodyBox").Text);
                Assert.True(Find<CheckBox>(view, "Base64Box").IsChecked);
                Click(view, "AddButton");

                AutoResponderRule rule = Assert.Single(view.Rules.Items);
                Assert.Equal(AutoResponderMatchMode.Exact, rule.MatchMode);
                Assert.Equal("GET", rule.Method);
                Assert.Equal("https://example.com/", rule.Pattern);
                Assert.NotNull(view.Rules.Match("GET", new Uri("https://example.com/")));
                Assert.Null(view.Rules.Match("GET", new Uri("https://example.com/other")));
            });
        }

        [Fact]
        public void CapturedResponse_RejectsFramedAndInconsistentResponses()
        {
            var framed = new ProxyConnectionModel(1, "200", DateTime.Now, TimeSpan.Zero,
                "https", "example.com", "GET", "/", "GET / HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n",
                new byte[] { 0, 255 }, "127.0.0.1");
            var inconsistent = new ProxyConnectionModel(2, "201", DateTime.Now, TimeSpan.Zero,
                "https", "example.com", "GET", "/", "GET / HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n",
                new byte[] { 0, 255 }, "127.0.0.1");
            var uninspectable = new ProxyConnectionModel(3, "200", DateTime.Now, TimeSpan.Zero,
                "https", "example.com", "GET", "/", "GET / HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n",
                new byte[] { 0, 255 }, "127.0.0.1");
            uninspectable.SetHeaderProvenance(XMAT.DataAbstractionLayer.HeaderProvenance.Uninspectable);
            var oversized = new ProxyConnectionModel(4, "200", DateTime.Now, TimeSpan.Zero,
                "https", "example.com", "GET", "/", "GET / HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n",
                new byte[1024 * 1024 + 1], "127.0.0.1");
            var wildcardMethod = new ProxyConnectionModel(5, "200", DateTime.Now, TimeSpan.Zero,
                "https", "example.com", "*", "/", "* / HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n",
                Array.Empty<byte>(), "127.0.0.1");
            var connectMethod = new ProxyConnectionModel(6, "200", DateTime.Now, TimeSpan.Zero,
                "https", "example.com", "CONNECT", "/", "CONNECT / HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n",
                Array.Empty<byte>(), "127.0.0.1");

            Assert.False(AutoResponderRule.TryCreateFromCapturedResponse(framed, out _, out bool hasTransferEncoding));
            Assert.True(hasTransferEncoding);
            Assert.False(AutoResponderRule.TryCreateFromCapturedResponse(inconsistent, out _, out _));
            Assert.False(AutoResponderRule.TryCreateFromCapturedResponse(uninspectable, out _, out _));
            Assert.False(AutoResponderRule.TryCreateFromCapturedResponse(oversized, out _, out _));
            Assert.False(AutoResponderRule.TryCreateFromCapturedResponse(wildcardMethod, out _, out _));
            Assert.False(AutoResponderRule.TryCreateFromCapturedResponse(connectMethod, out _, out _));
        }

        // Space toggles the selected rules, Alt+Up/Down moves them, Delete removes them (asking for several); a switch
        // toggles its rule, by click or UI Automation. A rule's accessible name says what it does and whether it is on.
        [Fact]
        public void RuleList_KeysAndSwitchesChangeTheRulesAndKeepTheirSelectionAndFocus()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.AddRange(new[] { Rule("/a"), Rule("/b", enabled: false), Rule("/c") });
                Guid[] ids = rules.Items.Select(rule => rule.Id).ToArray();
                AutoResponderView view = Show(window, rules);
                var questions = new List<string>();
                bool answer = false;
                view.ConfirmDestructive = (question, action) =>
                {
                    questions.Add(question + " " + action);
                    return answer;
                };
                var list = Find<ListBox>(view, "RuleList");
                Assert.Equal(new[]
                {
                    "Respond 200 for GET exactly https://example.com/a, turned on",
                    "Respond 200 for GET exactly https://example.com/b, turned off",
                    "Respond 200 for GET exactly https://example.com/c, turned on",
                }, Names(list));
                Assert.All(rules.Items, rule => Assert.Equal("Turn this rule on or off", AutomationName(Switch(list, rule))));

                list.SelectedItems.Add(rules.Items[0]);
                list.SelectedItems.Add(rules.Items[1]);
                Assert.True(Container(list, rules.Items[1]).Focus());
                Assert.True(Press(Key.Space));
                Assert.Equal(new[] { true, true, true }, rules.Items.Select(rule => rule.Enabled));
                Assert.Equal(new[] { ids[0], ids[1] }, SelectedIds(list));
                Assert.Equal(ids[1], FocusedRule().Id);
                Assert.True(Press(Key.Space));
                Assert.Equal(new[] { false, false, true }, rules.Items.Select(rule => rule.Enabled));
                Assert.Equal(new[] { ids[0], ids[1] }, SelectedIds(list));
                Assert.Equal(ids[1], FocusedRule().Id);

                Assert.True(view.HandleRuleKey(Key.Down, ModifierKeys.Alt));
                Assert.Equal(new[] { ids[2], ids[0], ids[1] }, rules.Items.Select(rule => rule.Id));
                Assert.Equal(new[] { ids[0], ids[1] }, SelectedIds(list));
                Assert.Equal(ids[1], FocusedRule().Id);
                Assert.True(view.HandleRuleKey(Key.Up, ModifierKeys.Alt));
                Assert.Equal(ids, rules.Items.Select(rule => rule.Id));
                Assert.False(view.HandleRuleKey(Key.Up, ModifierKeys.None));
                Assert.False(view.HandleRuleKey(Key.Space, ModifierKeys.Control));
                Assert.False(view.HandleRuleKey(Key.Delete, ModifierKeys.Shift));
                Assert.False(view.HandleRuleKey(Key.A, ModifierKeys.None));

                Toggle(Switch(list, rules.Items[2]));
                Assert.Equal(new[] { false, false, false }, rules.Items.Select(rule => rule.Enabled));
                Assert.Equal(new[] { ids[0], ids[1] }, SelectedIds(list));
                ClickSwitch(Switch(list, rules.Items[2]));
                Assert.Equal(new[] { false, false, true }, rules.Items.Select(rule => rule.Enabled));
                Assert.Equal("Respond 200 for GET exactly https://example.com/c, turned on", Names(list)[2]);
                Assert.Equal(new[] { ids[0], ids[1] }, SelectedIds(list));
                Assert.Equal(ids[1], FocusedRule().Id);

                Assert.True(Press(Key.Delete));
                Assert.Equal(new[] { "Remove the 2 selected rules? Remove rules" }, questions);
                Assert.Equal(ids, rules.Items.Select(rule => rule.Id));
                answer = true;
                Assert.True(Press(Key.Delete));
                Assert.Equal(2, questions.Count);
                Assert.Equal(ids[2], Assert.Single(rules.Items).Id);
                Assert.Equal(new[] { ids[2] }, SelectedIds(list));
                Assert.Equal(ids[2], FocusedRule().Id);
                Assert.True(Press(Key.Delete));
                Assert.Equal(2, questions.Count);
                Assert.Empty(rules.Items);
                Assert.True(list.IsKeyboardFocusWithin);
            });
        }

        // Add selects the new rule so that Update changes it; turning the selected rule on leaves the editor's edits alone.
        [Fact]
        public void Editor_UpdateKeepsTheRulesIdAndSwitchAndAddSelectsTheNewRule()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.Add(Rule("/existing", enabled: false));
                AutoResponderView view = Show(window, rules);
                var list = Find<ListBox>(view, "RuleList");
                var pattern = Find<TextBox>(view, "PatternBox");
                list.SelectedItem = rules.Items[0];
                WpfTestHost.Pump();
                Assert.Equal("https://example.com/existing", pattern.Text);
                Find<TextBox>(view, "StatusBox").Text = "202";
                Click(view, "UpdateButton");
                AutoResponderRule updated = Assert.Single(rules.Items);
                Assert.Equal((202, false), (updated.Status, updated.Enabled));
                Assert.Same(updated, list.SelectedItem);

                pattern.Text = "https://example.com/edited";
                Assert.True(view.HandleRuleKey(Key.Space, ModifierKeys.None));
                Assert.True(Assert.Single(rules.Items).Enabled);
                Assert.Same(rules.Items[0], list.SelectedItem);
                Assert.Equal("https://example.com/edited", pattern.Text);

                pattern.Text = "https://example.com/new";
                Find<TextBox>(view, "StatusBox").Text = "200";
                Click(view, "AddButton");
                Assert.Equal(2, rules.Items.Count);
                AutoResponderRule added = rules.Items[1];
                Assert.Equal(("https://example.com/new", true), (added.Pattern, added.Enabled));
                Assert.Same(added, list.SelectedItem);
                Find<TextBox>(view, "StatusBox").Text = "418";
                Click(view, "UpdateButton");
                Assert.Equal(new[] { 202, 418 }, rules.Items.Select(rule => rule.Status));
                Assert.Equal(added.Id, rules.Items[1].Id);

                list.SelectAll();
                WpfTestHost.Pump();
                Assert.False(Find<Button>(view, "UpdateButton").IsEnabled);
                Click(view, "UpdateButton");
                Assert.Equal("Select one rule to update.", Find<TextBlock>(view, "NoticeText").Text);
                Assert.Equal(new[] { 202, 418 }, rules.Items.Select(rule => rule.Status));
            });
        }

        // The first turned-on rule that matches, in list order, as if AutoResponder were on (saying so when off), then the
        // unmatched request policy. The selected session can be tested; a request that cannot be sent is not.
        [Fact]
        public void Test_SaysWhichRuleAnswersARequest()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                AutoResponderRule drop = new("/a", "*", 0, string.Empty, string.Empty, 0,
                    matchMode: AutoResponderMatchMode.Contains, action: AutoResponderAction.Drop);
                rules.AddRange(new[] { Rule("/a", status: 201), drop, Rule("/off", enabled: false) });
                AutoResponderView view = Show(window, rules);
                var result = Find<TextBlock>(view, "TestResultText");
                string Test(string method, string url)
                {
                    Find<TextBox>(view, "TestMethodBox").Text = method;
                    Find<TextBox>(view, "TestUrlBox").Text = url;
                    WpfTestHost.Complete(view.TestAsync(), Patience);
                    return result.Text;
                }

                Assert.Equal("Rule 1 answers: Respond 201 for GET exactly https://example.com/a.", Test("GET", "https://example.com/a"));
                Assert.Equal("Rule 2 answers: Close without a response for URLs containing /a.", Test("POST", "https://example.com/a"));
                Assert.True(rules.Move(new[] { drop }, -1));
                Assert.Equal("Rule 1 answers: Close without a response for URLs containing /a.", Test("GET", "https://example.com/a"));
                Assert.Equal("No rule matches, so the request goes to its server.", Test("GET", "https://example.com/off"));
                rules.LocalNotFound = true;
                Assert.Equal("No rule matches, so the request gets a local 404.", Test("GET", "https://example.com/off"));
                rules.Enabled = false;
                Assert.Equal(
                    "No rule matches, so the request gets a local 404. AutoResponder rules are not enabled now, so no request is answered until you select Enable AutoResponder rules.",
                    Test("GET", "https://example.com/off"));
                foreach ((string method, string url) in new[]
                {
                    ("", "https://example.com/a"), ("G ET", "https://example.com/a"), ("*", "https://example.com/a"),
                    ("GET", "example.com/a"), ("GET", "ftp://example.com/a"), ("GET", "https://user:secret@example.com/a"),
                    ("GET", "https://example.com/a#part"),
                })
                {
                    Assert.Equal(
                        "Enter a method and an absolute HTTP or HTTPS URL without a user name, password or fragment.", Test(method, url));
                }

                rules.Enabled = true;
                view.SelectedCapture = Session(9, "/a", "POST");
                WpfTestHost.Pump();
                Click(view, "TestSelectedSessionButton");
                PumpUntil(() => result.Text.StartsWith("Rule", StringComparison.Ordinal));
                Assert.Equal("POST", Find<TextBox>(view, "TestMethodBox").Text);
                Assert.Equal("https://example.com/a", Find<TextBox>(view, "TestUrlBox").Text);
                Assert.Equal("Rule 1 answers: Close without a response for URLs containing /a.", result.Text);
            });
        }

        // As the command line reads it; a cancelled, declined, invalid or unreadable load changes nothing.
        [Fact]
        public void Load_AsksAndThenReplacesTheRulesWithAutoResponderOff()
        {
            using var directory = new CliTestDirectory();
            var source = new AutoResponderRules();
            source.AddRange(new[] { Rule("/one"), Rule("/two", enabled: false) });
            source.LocalNotFound = true;
            string file = Path.Join(directory.Root, "rules.json");
            File.WriteAllText(file, source.Export());
            string invalid = Path.Join(directory.Root, "invalid.json");
            File.WriteAllText(invalid, "{ not json");
            string missing = Path.Join(directory.Root, "missing.json");

            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                AutoResponderRule kept = Rule("/kept");
                rules.Add(kept);
                AutoResponderView view = Show(window, rules);
                var questions = new List<(string Question, string Action)>();
                bool answer = false;
                string chosen = null;
                view.ChooseLoadFile = () => chosen;
                view.ConfirmDestructive = (question, action) =>
                {
                    questions.Add((question, action));
                    return answer;
                };
                var notice = Find<TextBlock>(view, "NoticeText");
                void AssertUnchanged()
                {
                    Assert.Same(kept, Assert.Single(rules.Items));
                    Assert.True(rules.Enabled);
                    Assert.False(rules.LocalNotFound);
                }

                WpfTestHost.Complete(view.LoadAsync(), Patience);
                Assert.Empty(questions);
                AssertUnchanged();
                chosen = invalid;
                WpfTestHost.Complete(view.LoadAsync(), Patience);
                Assert.Equal(
                    "This is not a valid AutoResponder rule file, or it is larger than 4 MiB. The rules are unchanged.", notice.Text);
                chosen = missing;
                WpfTestHost.Complete(view.LoadAsync(), Patience);
                Assert.Equal(
                    "The rule file could not be read. Rule files are read only from local drives, not from network shares or through links. The rules are unchanged.",
                    notice.Text);
                Assert.Empty(questions);
                AssertUnchanged();

                chosen = file;
                WpfTestHost.Complete(view.LoadAsync(), Patience);
                Assert.Equal(
                    ("Replace the rules and the unmatched request policy with the 2 rules in this file? Automatic responses will be off until you select Enable AutoResponder rules. Once they are on, requests that no rule matches get a local 404 and never reach their servers.",
                    "Replace rules"),
                    Assert.Single(questions));
                AssertUnchanged();

                answer = true;
                WpfTestHost.Complete(view.LoadAsync(), Patience);
                Assert.Equal(2, questions.Count);
                Assert.False(rules.Enabled);
                Assert.True(rules.LocalNotFound);
                Assert.Equal(
                    source.Items.Select(rule => (rule.Id, rule.Pattern, rule.Enabled)),
                    rules.Items.Select(rule => (rule.Id, rule.Pattern, rule.Enabled)));
                Assert.Equal(
                    "Loaded 2 rules. Automatic responses are off: review the rules, then select Enable AutoResponder rules.", notice.Text);
                Assert.False(Find<CheckBox>(view, "EnabledBox").IsChecked);
                Assert.Null(rules.Match("GET", new Uri("https://example.com/one")));
            });
        }

        // After the last rule and selected, one shown in the editor; sessions that can't become rules are counted. More
        // than 128 sessions or rules, or a view that cannot change its rules, adds none.
        [Fact]
        public void AddRulesFromSessions_AddsTurnedOffRulesTogetherOrNone()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.Add(Rule("/first"));
                AutoResponderView view = Show(window, rules);
                var list = Find<ListBox>(view, "RuleList");
                var notice = Find<TextBlock>(view, "NoticeText");
                void Add(params ProxyConnectionModel[] sessions) =>
                    WpfTestHost.Complete(view.AddRulesFromSessionsAsync(sessions), Patience);

                Add(Session(1, "/one"));
                Assert.Equal(2, rules.Items.Count);
                AutoResponderRule one = rules.Items[1];
                Assert.Equal(
                    ("https://example.com/one", "GET", 200, AutoResponderMatchMode.Exact, "b2s=", true, false),
                    (one.Pattern, one.Method, one.Status, one.MatchMode, one.BodyText, one.BodyIsBase64, one.Enabled));
                Assert.Same(one, list.SelectedItem);
                Assert.Equal("https://example.com/one", Find<TextBox>(view, "PatternBox").Text);
                Assert.Equal("Added one rule, turned off. Review its URL, headers and body for private data, then turn it on.", notice.Text);
                Assert.Null(rules.Match("GET", new Uri("https://example.com/one")));

                Add(Session(2, "/two"), Framed(3, "/framed"), Framed(4, "/framed-too"), Session(5, "/five", "POST"));
                Assert.Equal(
                    new[] { "https://example.com/first", "https://example.com/one", "https://example.com/two", "https://example.com/five" },
                    rules.Items.Select(rule => rule.Pattern));
                Assert.Equal(new[] { rules.Items[2].Id, rules.Items[3].Id }, SelectedIds(list));
                Assert.Equal(
                    "Added 2 rules, turned off. Review each rule's URL, headers and body for private data, then turn it on. 2 sessions were left out: they have no complete response of at most 1 MiB that can be replayed.",
                    notice.Text);
                Assert.Equal("https://example.com/one", Find<TextBox>(view, "PatternBox").Text);

                Add(Framed(6, "/framed"));
                Assert.Equal("No rule was added: the session has no complete response of at most 1 MiB that can be replayed.", notice.Text);
                Add(Framed(6, "/framed"), Framed(7, "/framed-too"));
                Assert.Equal(
                    "No rules were added: none of the 2 sessions has a complete response of at most 1 MiB that can be replayed.", notice.Text);
                Add(Enumerable.Range(10, 129).Select(number => Session(number, "/many" + number)).ToArray());
                Assert.Equal("Select at most 128 sessions to create AutoResponder rules.", notice.Text);
                Assert.Equal(4, rules.Items.Count);

                view.IsEnabled = false;
                notice.Text = string.Empty;
                Add(Session(8, "/read-only"));
                Assert.Equal(4, rules.Items.Count);
                Assert.Empty(notice.Text);
                view.IsEnabled = true;

                rules.AddRange(Enumerable.Range(0, 123).Select(number => Rule("/fill" + number)).ToArray());
                Add(Session(20, "/x"), Session(21, "/y"));
                Assert.Equal("No rules were added: AutoResponder holds at most 128 rules. Remove some rules first.", notice.Text);
                Assert.Equal(127, rules.Items.Count);
                Add(Session(22, "/z"));
                Assert.Equal(128, rules.Items.Count);
            });
        }

        // Sessions that can't become rules are left out and counted; the tab shows with the new rules selected.
        [Fact]
        public void CreateRulesMenu_MakesTurnedOffRulesFromTheSelectionAndShowsThem()
        {
            application.Run(window =>
            {
                (CaptureConnectionView view, DataGrid grid, WebServiceDeviceCaptureController controller) =
                    ShowCapture(window, readOnly: false, Session(1, "/one"), Framed(2, "/framed"), Session(3, "/three", "POST"));
                AutoResponderRules rules = controller.AutoResponder;
                ProxyConnectionModel[] rows = controller.ProxyConnections.ToArray();
                var tab = (TabItem)view.FindName("AutoResponderTab");
                var editor = (AutoResponderView)view.FindName("AutoResponderEditor");
                grid.SelectedItem = rows[0];
                WpfTestHost.Pump();
                MenuItem item = CreateRulesItem(grid, rows[0]);
                Assert.True(item.IsEnabled);
                Assert.Null(item.ToolTip);
                Assert.Equal("Create an AutoResponder rule from this session", AutomationName(item));

                grid.SelectAll();
                WpfTestHost.Pump();
                Assert.False(tab.IsSelected);
                item = CreateRulesItem(grid, rows[1]);
                Assert.True(item.IsEnabled);
                Assert.Equal("Create AutoResponder rules from 3 sessions", AutomationName(item));
                Assert.Equal(rows, Assert.IsAssignableFrom<IReadOnlyList<ProxyConnectionModel>>(item.CommandParameter));
                WebServiceProxyCommands.CreateAutoResponderRules.Execute(item.CommandParameter, item.CommandTarget);
                PumpUntil(() => rules.Items.Count == 2);
                Assert.True(tab.IsSelected);
                Assert.Equal(
                    new[] { ("https://example.com/one", "GET"), ("https://example.com/three", "POST") },
                    rules.Items.Select(rule => (rule.Pattern, rule.Method)));
                Assert.All(rules.Items, rule => Assert.False(rule.Enabled));
                Assert.Equal(0, rules.ActiveRuleCount);
                Assert.Equal(rules.Items.Select(rule => rule.Id), SelectedIds(Find<ListBox>(editor, "RuleList")));
                Assert.Equal(
                    "Added 2 rules, turned off. Review each rule's URL, headers and body for private data, then turn it on. One session was left out: it has no complete response of at most 1 MiB that can be replayed.",
                    Find<TextBlock>(editor, "NoticeText").Text);
            });
        }

        // The item is off, with a tooltip saying why, for read-only rows and for too many. A drag of too many rows lends a
        // refusal that the tab explains once per drag, while the pressed row is still lent to a composer.
        [Fact]
        public void CreateRulesMenu_SaysWhyItIsOffForTooManySessions()
        {
            application.Run(window =>
            {
                ProxyConnectionModel[] rows = Enumerable.Range(1, 129).Select(number => Session(number, "/row" + number)).ToArray();
                (CaptureConnectionView view, DataGrid grid, WebServiceDeviceCaptureController controller) = ShowCapture(window, readOnly: false, rows);
                var tab = (TabItem)view.FindName("AutoResponderTab");
                var editor = (AutoResponderView)view.FindName("AutoResponderEditor");
                tab.IsSelected = true;
                grid.SelectAll();
                WpfTestHost.Pump();
                var list = Find<ListBox>(editor, "RuleList");
                var notice = Find<TextBlock>(editor, "NoticeText");
                var announced = new List<UIElement>();
                void Record(UIElement element) => announced.Add(element);
                LiveRegion.Announced += Record;
                try
                {
                    MenuItem item = CreateRulesItem(grid, rows[0]);
                    Assert.False(item.IsEnabled);
                    Assert.Null(item.CommandParameter);
                    Assert.Equal("Select at most 128 sessions to create AutoResponder rules.", item.ToolTip);
                    Assert.True(ToolTipService.GetShowOnDisabled(item));
                    Assert.Equal("Create AutoResponder rules from 129 sessions", AutomationName(item));

                    using (CaptureConnectionView.SessionDrag refused = view.BeginRowDrag(rows[0]))
                    {
                        Assert.Equal(new[] { ComposerSessionDrag.Format, AutoResponderSessionDrag.Format }, refused.Data.GetFormats(false));
                        Assert.True(AutoResponderSessionDrag.Peek(refused.Data).TooMany);
                        Assert.Equal(DragDropEffects.None, DragOver(list, refused.Data));
                        WpfTestHost.Pump();
                        Assert.Equal(DragDropEffects.None, DragOver(list, refused.Data));
                        WpfTestHost.Pump();
                        Assert.Equal("Select at most 128 sessions to create AutoResponder rules.", notice.Text);
                        Assert.Single(announced, element => element == notice);
                        Drop(list, refused.Data);
                        WpfTestHost.Pump();
                        Assert.Empty(controller.AutoResponder.Items);
                    }

                    using (CaptureConnectionView.SessionDrag again = view.BeginRowDrag(rows[0]))
                    {
                        Assert.Equal(DragDropEffects.None, DragOver(list, again.Data));
                        WpfTestHost.Pump();
                        Assert.Equal(2, announced.Count(element => element == notice));
                    }

                    grid.SelectedItems.Remove(rows[^1]);
                    WpfTestHost.Pump();
                    item = CreateRulesItem(grid, rows[0]);
                    Assert.True(item.IsEnabled);
                    Assert.Null(item.ToolTip);
                    Assert.Equal(128, Assert.IsAssignableFrom<IReadOnlyList<ProxyConnectionModel>>(item.CommandParameter).Count);
                    using CaptureConnectionView.SessionDrag drag = view.BeginRowDrag(rows[0]);
                    Assert.Equal(rows[..128].Select(row => row.Path), AutoResponderSessionDrag.Take(drag.Data).Select(row => row.Path));
                }
                finally
                {
                    LiveRegion.Announced -= Record;
                }
            });
        }

        [Fact]
        public void CreateRulesMenu_SaysWhyItIsOffForReadOnlyCaptures()
        {
            application.Run(window =>
            {
                (CaptureConnectionView view, DataGrid grid, WebServiceDeviceCaptureController controller) =
                    ShowCapture(window, readOnly: true, Session(1, "/one"));
                ProxyConnectionModel row = controller.ProxyConnections[0];
                var tab = (TabItem)view.FindName("AutoResponderTab");
                var editor = (AutoResponderView)view.FindName("AutoResponderEditor");
                grid.SelectedItem = row;
                WpfTestHost.Pump();
                MenuItem item = CreateRulesItem(grid, row);
                Assert.False(item.IsEnabled);
                Assert.Equal("This capture is read-only. AutoResponder rules apply only to live captures.", item.ToolTip);
                Assert.True(ToolTipService.GetShowOnDisabled(item));

                WebServiceProxyCommands.CreateAutoResponderRules.Execute(item.CommandParameter, item.CommandTarget);
                WpfTestHost.Pump();
                Assert.False(tab.IsSelected);
                Assert.False(tab.IsEnabled);
                Assert.False(editor.IsEnabled);
                WpfTestHost.Complete(editor.AddRulesFromSessionsAsync(new[] { row }), Patience);
                using (CaptureConnectionView.SessionDrag drag = view.BeginRowDrag(row))
                {
                    var list = Find<ListBox>(editor, "RuleList");
                    Assert.Equal(DragDropEffects.None, DragOver(list, drag.Data));
                    Drop(list, drag.Data);
                    WpfTestHost.Pump();
                }

                Assert.Empty(controller.AutoResponder.Items);
            });
        }

        // Selected rows are lent once, as copies through an opaque id; an ended drag lends nothing. The pressed row is also
        // lent to a composer when it is selected, alone or with others.
        [Fact]
        public void DroppingSessionsOnTheRules_MakesTheRulesThatTheMenuMakes()
        {
            application.Run(window =>
            {
                (CaptureConnectionView view, DataGrid grid, WebServiceDeviceCaptureController controller) =
                    ShowCapture(window, readOnly: false, Session(1, "/one"), Framed(2, "/framed"), Session(3, "/three", "POST"));
                AutoResponderRules rules = controller.AutoResponder;
                ProxyConnectionModel[] rows = controller.ProxyConnections.ToArray();
                var editor = (AutoResponderView)view.FindName("AutoResponderEditor");
                var list = Find<ListBox>(editor, "RuleList");
                grid.SelectAll();
                WpfTestHost.Pump();
                MenuItem item = CreateRulesItem(grid, rows[1]);
                WebServiceProxyCommands.CreateAutoResponderRules.Execute(item.CommandParameter, item.CommandTarget);
                PumpUntil(() => rules.Items.Count == 2);
                string[] made = Shapes(rules);
                rules.RemoveRange(rules.Items.ToArray());
                WpfTestHost.Pump();

                IDataObject data;
                using (CaptureConnectionView.SessionDrag drag = view.BeginRowDrag(rows[0]))
                {
                    data = drag.Data;
                    Assert.Equal(new[] { ComposerSessionDrag.Format, AutoResponderSessionDrag.Format }, data.GetFormats(false));
                    string id = Assert.IsType<string>(data.GetData(AutoResponderSessionDrag.Format));
                    Assert.DoesNotContain("example", id, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(DragDropEffects.Copy, DragOver(list, data));
                    Drop(list, data);
                    PumpUntil(() => rules.Items.Count == 2);
                    Assert.Equal(made, Shapes(rules));
                    Assert.Equal(rules.Items.Select(rule => rule.Id), SelectedIds(list));
                    Assert.Equal(DragDropEffects.None, DragOver(list, data));
                    Drop(list, data);
                    WpfTestHost.Pump();
                    Assert.Equal(2, rules.Items.Count);
                }

                CaptureConnectionView.SessionDrag ended = view.BeginRowDrag(rows[0]);
                ended.Dispose();
                Assert.False(AutoResponderSessionDrag.IsLending(ended.Data));
                Assert.Equal(DragDropEffects.None, DragOver(list, ended.Data));
                Drop(list, ended.Data);
                WpfTestHost.Pump();
                Assert.Equal(2, rules.Items.Count);

                grid.SelectedItem = rows[2];
                WpfTestHost.Pump();
                using CaptureConnectionView.SessionDrag single = view.BeginRowDrag(rows[2]);
                Assert.Equal(new[] { ComposerSessionDrag.Format, AutoResponderSessionDrag.Format }, single.Data.GetFormats(false));
                ProxyConnectionModel lent = Assert.Single(AutoResponderSessionDrag.Take(single.Data));
                Assert.NotSame(rows[2], lent);
                Assert.Equal(("POST", "/three"), (lent.Method, lent.Path));
            });
        }

        // How many rules are on and whether unmatched requests get a local 404; nothing while AutoResponder is off.
        [Fact]
        public void AutoResponderTab_NameSaysWhatAppliesToRequestsNow()
        {
            application.Run(window =>
            {
                (CaptureConnectionView view, _, WebServiceDeviceCaptureController controller) = ShowCapture(window, readOnly: false);
                AutoResponderRules rules = controller.AutoResponder;
                var tab = (TabItem)view.FindName("AutoResponderTab");
                string Name()
                {
                    WpfTestHost.Pump();
                    string name = AutomationName(tab);
                    Assert.Equal(name, Assert.Single(Descendants(tab).OfType<TextBlock>(), text => text.Text.StartsWith("AutoResponder", StringComparison.Ordinal)).Text);
                    return name;
                }

                Assert.Equal("AutoResponder", Name());
                rules.AddRange(new[] { Rule("/a"), Rule("/b"), Rule("/c", enabled: false) });
                Assert.Equal("AutoResponder (2 active)", Name());
                rules.LocalNotFound = true;
                Assert.Equal("AutoResponder (2 active, unmatched 404)", Name());
                rules.SetEnabled(rules.Items.Take(2).ToArray(), false);
                Assert.Equal("AutoResponder (unmatched 404)", Name());
                rules.Enabled = false;
                Assert.Equal("AutoResponder", Name());
            });
        }

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        private static AutoResponderRule Rule(string path, bool enabled = true, int status = 200) =>
            new("https://example.com" + path, "GET", status, string.Empty, string.Empty, 0,
                matchMode: AutoResponderMatchMode.Exact, enabled: enabled);

        // A session whose complete 2-byte response can become a rule.
        private static ProxyConnectionModel Session(int number, string path, string method = "GET") =>
            new(number, "200", DateTime.Now, TimeSpan.Zero, "https", "example.com", method, path,
                $"{method} {path} HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\n", "ok"u8.ToArray(), "127.0.0.1");

        // A session whose response keeps its chunked framing, so it cannot become a rule.
        private static ProxyConnectionModel Framed(int number, string path) =>
            new(number, "200", DateTime.Now, TimeSpan.Zero, "https", "example.com", "GET", path,
                $"GET {path} HTTP/1.1\r\n", Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", "ok"u8.ToArray(), "127.0.0.1");

        private static AutoResponderView Show(Window window, AutoResponderRules rules)
        {
            var view = new AutoResponderView { Rules = rules };
            window.Width = 1100;
            window.Height = 760;
            WpfTestHost.Show(window, view);
            return view;
        }

        private static (CaptureConnectionView View, DataGrid Grid, WebServiceDeviceCaptureController Controller) ShowCapture(
            Window window, bool readOnly, params ProxyConnectionModel[] rows)
        {
            var controller = new WebServiceDeviceCaptureController("Test device", DeviceType.Unknown, false, new ProxyPortPool());
            foreach (ProxyConnectionModel row in rows)
            {
                controller.ProxyConnections.Add(row);
            }

            var view = new CaptureConnectionView { AutoScroll = false };
            var grid = (DataGrid)view.FindName("ConnectionList");
            grid.IsSynchronizedWithCurrentItem = false;
            view.DataContext = new TestCaptureContext(controller, "Test device", readOnly, DeviceType.Unknown);
            CaptureProcessFilterViewTests.ShowCaptureView(window, view);
            return (view, grid, controller);
        }

        // Read after the context menu has closed.
        private static MenuItem CreateRulesItem(DataGrid grid, ProxyConnectionModel row)
        {
            ContextMenu menu = CaptureProcessFilterViewTests.Open(CaptureProcessFilterViewTests.Container(grid, row));
            try
            {
                return menu.Items.OfType<MenuItem>().Single(item => item.Command == WebServiceProxyCommands.CreateAutoResponderRules);
            }
            finally
            {
                menu.IsOpen = false;
                WpfTestHost.Pump();
            }
        }

        private static void PumpUntil(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(clock.Elapsed < Patience, "The view did not finish in time.");
                WpfTestHost.Pump();
            }
        }

        private static T Find<T>(FrameworkElement view, string name) where T : FrameworkElement =>
            Assert.IsType<T>(view.FindName(name));

        private static void Click(FrameworkElement view, string name)
        {
            Button button = Find<Button>(view, name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        }

        private static string AutomationName(UIElement element) => UIElementAutomationPeer.CreatePeerForElement(element).GetName();

        private static ListBoxItem Container(ListBox list, AutoResponderRule rule)
        {
            list.ScrollIntoView(rule);
            WpfTestHost.Pump();
            return Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(rule));
        }

        private static string[] Names(ListBox list) =>
            list.Items.OfType<AutoResponderRule>().Select(rule => AutomationName(Container(list, rule))).ToArray();

        private static Guid[] SelectedIds(ListBox list) =>
            list.Items.OfType<AutoResponderRule>().Where(list.SelectedItems.Contains).Select(rule => rule.Id).ToArray();

        private static AutoResponderRule FocusedRule() =>
            Assert.IsType<AutoResponderRule>(Assert.IsType<ListBoxItem>(Keyboard.FocusedElement).DataContext);

        private static bool Press(Key key)
        {
            var target = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
            target.RaiseEvent(args);
            WpfTestHost.Pump();
            return args.Handled;
        }

        private static CheckBox Switch(ListBox list, AutoResponderRule rule) =>
            Assert.Single(Descendants(Container(list, rule)).OfType<CheckBox>());

        // What a screen reader's toggle does: the check box changes without a click.
        private static void Toggle(CheckBox box)
        {
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(
                UIElementAutomationPeer.CreatePeerForElement(box).GetPattern(PatternInterface.Toggle));
            toggle.Toggle();
            WpfTestHost.Pump();
        }

        // What a mouse click does: the check box changes, then raises Click.
        private static void ClickSwitch(CheckBox box)
        {
            MethodInfo click = typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(click);
            click.Invoke(box, null);
            WpfTestHost.Pump();
        }

        private static DragDropEffects DragOver(UIElement target, IDataObject data)
        {
            DragEventArgs args = DragArgs(target, data, DragDrop.DragOverEvent);
            target.RaiseEvent(args);
            return args.Effects;
        }

        private static void Drop(UIElement target, IDataObject data) => target.RaiseEvent(DragArgs(target, data, DragDrop.DropEvent));

        // Drag events have no public constructor; the drag and drop manager makes them as this does.
        private static DragEventArgs DragArgs(UIElement target, IDataObject data, RoutedEvent routedEvent)
        {
            ConstructorInfo constructor = typeof(DragEventArgs).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(IDataObject), typeof(DragDropKeyStates), typeof(DragDropEffects), typeof(DependencyObject), typeof(Point) },
                modifiers: null);
            Assert.NotNull(constructor);
            var args = (DragEventArgs)constructor.Invoke(
                new object[] { data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Copy, target, new Point(4, 4) });
            args.RoutedEvent = routedEvent;
            return args;
        }

        // Each rule as the drop and the menu make it, without its ID.
        private static string[] Shapes(AutoResponderRules rules) => rules.Items
            .Select(rule => string.Join("|", rule.Pattern, rule.Method, rule.Status, rule.HeadersText, rule.BodyText,
                rule.BodyIsBase64, rule.MatchMode, rule.Enabled, rule.Action, rule.DelayMilliseconds))
            .ToArray();

        private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, index);
                yield return child;
                foreach (DependencyObject descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }
    }
}
