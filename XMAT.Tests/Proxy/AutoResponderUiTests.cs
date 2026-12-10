// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Proxy
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class AutoResponderUiTests(CaptureUiApplicationFixture application)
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

        private static T Find<T>(AutoResponderView view, string name) where T : FrameworkElement =>
            Assert.IsType<T>(view.FindName(name));

        private static void Click(AutoResponderView view, string name)
        {
            Button button = Find<Button>(view, name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        }
    }
}
