// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using XMAT.Operations;
using XMAT.Operations.AutoResponder;
using XMAT.Operations.Storage;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Proxy
{
    // Load rules and Save rules, and what the AutoResponder tab says when the rules no longer fit in a rule file.
    public partial class AutoResponderUiTests
    {
        private const string LoadOneQuestion =
            "Replace the rules and the unmatched request policy with the one rule in this file? Automatic responses will be off until you select Enable AutoResponder rules.";

        private const string RulesTooLarge =
            "The rules no longer fit in a rule file of 4 MiB, so Save rules cannot save them. Remove rules or make their bodies smaller before you save.";

        // The original look asks in the Windows message box; the new look in a window that marks the question destructive,
        // labels its action and defaults to Cancel, which changes nothing. The action replaces the rules.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Load_AsksInTheLooksMessage_WhoseDefaultAnswerChangesNothing(bool newLook)
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                AutoResponderRule kept = Rule("/kept");
                rules.Add(kept);
                AutoResponderView view = Show(window, rules);
                view.ChooseLoadFile = () => "rules.json";
                view.ReadRuleFile = (_, _) => Loaded("/loaded");
                var boxes = new List<(Window Owner, string Text, string Caption, MessageBoxButton Button, MessageBoxImage Icon, MessageBoxResult Default)>();
                var shown = new List<MessageWindow>();
                MessageBoxResult? answer = null;
                var spacing = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/XboxMultiplayerAnalysisTool;component/Styles/Spacing.xaml"),
                };
                bool wasNewLook = LookState.Current.IsNewLook;
                MessageWindow.ShowInWindows = (owner, text, caption, button, icon, defaultResult) =>
                {
                    boxes.Add((owner, text, caption, button, icon, defaultResult));
                    return answer ?? defaultResult;
                };
                MessageWindow.ShowModal = message =>
                {
                    shown.Add(message);
                    Button choice = answer is MessageBoxResult chosen
                        ? message.Choices.Single(item => item.Result == chosen).Button
                        : message.DefaultButton;
                    choice.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    return message.Result;
                };
                Application.Current.Resources.MergedDictionaries.Add(spacing);
                LookState.Current.IsNewLook = newLook;
                try
                {
                    WpfTestHost.Complete(view.LoadAsync(), Patience);
                    Assert.Same(kept, Assert.Single(rules.Items));
                    Assert.True(rules.Enabled);
                    if (newLook)
                    {
                        Assert.Empty(boxes);
                        MessageWindow message = Assert.Single(shown);
                        Assert.Same(window, message.Owner);
                        Assert.Equal(("AutoResponder", LoadOneQuestion, MessageBoxImage.Warning), (message.Caption, message.Message, message.Severity));
                        Assert.True(message.Panel.IsDestructive);
                        Assert.Equal(("Replace rules", MessageBoxResult.OK), (message.Choices[0].Label, message.Choices[0].Result));
                        Assert.Same(message.Choices.Single(choice => choice.Result == MessageBoxResult.Cancel).Button, message.DefaultButton);
                        Assert.Equal((MessageBoxResult.Cancel, MessageBoxResult.Cancel), (message.EscapeResult, message.Result));
                    }
                    else
                    {
                        Assert.Empty(shown);
                        Assert.Equal(
                            (window, LoadOneQuestion, "AutoResponder", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel),
                            Assert.Single(boxes));
                    }

                    answer = MessageBoxResult.OK;
                    WpfTestHost.Complete(view.LoadAsync(), Patience);
                    Assert.Equal("https://example.com/loaded", Assert.Single(rules.Items).Pattern);
                    Assert.False(rules.Enabled);
                }
                finally
                {
                    MessageWindow.ShowInWindows = null;
                    MessageWindow.ShowModal = null;
                    LookState.Current.IsNewLook = wasNewLook;
                    Application.Current.Resources.MergedDictionaries.Remove(spacing);
                }
            });
        }

        // Leaving the screen, showing other rules (even the same again) or a capture that can't change its rules while Load
        // reads stops the read, asks nothing and changes nothing. A later load reads, asks and replaces the rules.
        [Theory]
        [InlineData("removed")]
        [InlineData("closed")]
        [InlineData("switched")]
        [InlineData("disabled")]
        public void Load_WhoseViewChangesWhileItReads_AsksNothingAndChangesNothing(string change)
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                AutoResponderRule kept = Rule("/kept");
                rules.Add(kept);
                Window host = change == "closed"
                    ? new Window { Left = -12000, Top = -12000, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false }
                    : window;
                AutoResponderView view = Show(host, rules);
                using var began = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                CancellationToken read = default;
                view.ChooseLoadFile = () => "rules.json";
                view.ReadRuleFile = (_, token) =>
                {
                    read = token;
                    began.Set();
                    release.Wait(Patience);
                    return Loaded("/loaded");
                };
                var questions = new List<string>();
                view.ConfirmDestructive = (question, _) =>
                {
                    questions.Add(question);
                    return true;
                };

                Task load = view.LoadAsync();
                Assert.True(began.Wait(Patience));
                switch (change)
                {
                    case "removed":
                        window.Content = null;
                        break;
                    case "closed":
                        host.Close();
                        break;
                    case "switched":
                        view.Rules = new AutoResponderRules();
                        view.Rules = rules;
                        break;
                    default:
                        view.IsEnabled = false;
                        break;
                }

                WpfTestHost.Pump();
                release.Set();
                WpfTestHost.Complete(load, Patience);
                if (change != "disabled")
                {
                    Assert.True(read.IsCancellationRequested);
                }

                Assert.Empty(questions);
                Assert.Same(kept, Assert.Single(rules.Items));
                Assert.True(rules.Enabled);

                switch (change)
                {
                    case "removed":
                        window.Content = view;
                        break;
                    case "closed":
                        host.Content = null;
                        window.Content = view;
                        break;
                    case "disabled":
                        view.IsEnabled = true;
                        break;
                }

                WpfTestHost.Pump();
                WpfTestHost.Complete(view.LoadAsync(), Patience);
                Assert.False(read.IsCancellationRequested);
                Assert.Equal(new[] { LoadOneQuestion }, questions);
                Assert.Equal("https://example.com/loaded", Assert.Single(rules.Items).Pattern);
                Assert.False(rules.Enabled);
            });
        }

        // People may answer long after Load asked; a view that showed other rules meanwhile, even the same, changes none.
        [Fact]
        public void Load_WhoseViewShowsOtherRulesWhileItAsks_ChangesNoRules()
        {
            application.Run(window =>
            {
                var first = new AutoResponderRules();
                first.Add(Rule("/first"));
                var second = new AutoResponderRules();
                second.Add(Rule("/second"));
                AutoResponderView view = Show(window, first);
                view.ChooseLoadFile = () => "rules.json";
                view.ReadRuleFile = (_, _) => Loaded("/loaded");
                int asked = 0;
                view.ConfirmDestructive = (_, _) =>
                {
                    asked++;
                    view.Rules = second;
                    view.Rules = first;
                    return true;
                };

                WpfTestHost.Complete(view.LoadAsync(), Patience);
                Assert.Equal(1, asked);
                Assert.Equal("https://example.com/first", Assert.Single(first.Items).Pattern);
                Assert.True(first.Enabled);
                Assert.Equal("https://example.com/second", Assert.Single(second.Items).Pattern);
                Assert.True(second.Enabled);
                Assert.Empty(Find<TextBlock>(view, "NoticeText").Text);
            });
        }

        // Save asks first, naming the file as text that cannot reorder what is around it, then writes the rules and the
        // unmatched policy to a new private file. It never replaces a file, and without a name or consent writes none.
        [Fact]
        public void Save_AsksThenWritesTheRulesInANewFileThatLoadReads()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "rules\u202Egnp.json");
            const string Shown = @"rules\u202Egnp.json";
            application.Run(window =>
            {
                var rules = new AutoResponderRules { LocalNotFound = true };
                rules.AddRange(new[] { Rule("/one"), Rule("/two", enabled: false) });
                AutoResponderView view = Show(window, rules);
                var notice = Find<TextBlock>(view, "NoticeText");
                string chosen = null;
                int chooses = 0;
                var questions = new List<(string Question, string Action)>();
                bool consent = false;
                view.ChooseSaveFile = () =>
                {
                    chooses++;
                    return chosen;
                };
                view.ConfirmSave = (question, action) =>
                {
                    questions.Add((question, action));
                    return consent;
                };

                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal(1, chooses);
                Assert.Empty(questions);
                Assert.Empty(notice.Text);

                chosen = path;
                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal(
                    ($"Save every rule and the unmatched request policy in {Shown}? The file holds each rule's URL and its response headers and body, which can include credentials, cookies and other private data that anyone who reads the file can use.",
                    "Save rules"),
                    Assert.Single(questions));
                Assert.Equal("Save cancelled. Nothing was saved.", notice.Text);
                Assert.Empty(directory.Entries());

                consent = true;
                byte[] saved = new UTF8Encoding(false).GetBytes(rules.Export());
                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal(
                    $"Saved the rules in {Shown}. The file holds their URLs and their response headers and bodies: share it only as you would share them.",
                    notice.Text);
                Assert.Equal(saved, File.ReadAllBytes(path));
                OperationResult<AutoResponderRuleSet> read = AutoResponderRuleFileReader.Read(path, CancellationToken.None);
                Assert.True(read.Succeeded);
                Assert.True(read.Value.LocalNotFound);
                Assert.Equal(
                    rules.Items.Select(rule => (rule.Id, rule.Pattern, rule.Enabled)),
                    read.Value.Rules.Select(rule => (rule.Id, rule.Pattern, rule.Enabled)));

                rules.Add(Rule("/three"));
                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal($"Not saved: {Shown} already exists, and XMAT never replaces a file. Choose a new name.", notice.Text);
                Assert.Equal(saved, File.ReadAllBytes(path));
                Assert.Equal(new[] { Path.GetFileName(path) }, directory.Entries());
            });
        }

        // What Save says of a file that it did not write: only that nothing was saved, and why, without the file's name.
        [Theory]
        [InlineData(nameof(PrivateFilePublication.Unsupported),
            "Not saved: XMAT saves files privately, so only on a local NTFS drive: not on a network share or a drive with another file system, such as FAT, and not through a link. Choose another folder.")]
        [InlineData(nameof(PrivateFilePublication.Failed), "Not saved: the file could not be written. Nothing was saved.")]
        [InlineData(nameof(PrivateFilePublication.CleanupFailed),
            "Not saved, and XMAT could not remove the temporary file that it had begun in the folder that you chose, named .xmat- with a random name and .tmp. It can hold part of the rules: delete it.")]
        [InlineData(nameof(PrivateFilePublication.Cancelled), "Save cancelled. Nothing was saved.")]
        public void Save_SaysWhyItSavedNothing(string publication, string said)
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.Add(Rule("/one"));
                AutoResponderView view = Show(window, rules);
                view.ChooseSaveFile = () => @"C:\rules.json";
                view.ConfirmSave = (_, _) => true;
                view.PublishRuleFile = (_, _, _) => Enum.Parse<PrivateFilePublication>(publication);

                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal(said, Find<TextBlock>(view, "NoticeText").Text);
            });
        }

        // A file that people agreed to is finished even when the view shows other rules meanwhile, which then says nothing.
        [Fact]
        public void Save_WhileItWrites_TakesNoOtherSave_AndFinishesSilentlyForAViewThatShowsOtherRules()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.Add(Rule("/one"));
                AutoResponderView view = Show(window, rules);
                var save = Find<Button>(view, "SaveButton");
                var notice = Find<TextBlock>(view, "NoticeText");
                int chooses = 0;
                view.ChooseSaveFile = () =>
                {
                    chooses++;
                    return @"C:\rules.json";
                };
                view.ConfirmSave = (_, _) => true;
                using var began = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                CancellationToken publishing = default;
                byte[] written = null;
                view.PublishRuleFile = (_, write, token) =>
                {
                    publishing = token;
                    began.Set();
                    release.Wait(Patience);
                    using var stream = new MemoryStream();
                    write(stream);
                    written = stream.ToArray();
                    return PrivateFilePublication.Published;
                };
                byte[] expected = new UTF8Encoding(false).GetBytes(rules.Export());

                Task saving = view.SaveAsync();
                PumpUntil(() => began.IsSet);
                WpfTestHost.Pump();
                Assert.False(save.IsEnabled);
                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal(1, chooses);

                view.Rules = new AutoResponderRules();
                WpfTestHost.Pump();
                Assert.False(save.IsEnabled);
                release.Set();
                WpfTestHost.Complete(saving, Patience);
                Assert.False(publishing.IsCancellationRequested);
                Assert.Equal(expected, written);
                Assert.Empty(notice.Text);
                Assert.True(save.IsEnabled);
            });
        }

        // If the view showed other rules, even the same again, while people chose or answered, it writes and says nothing.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Save_WhoseViewShowsOtherRulesBeforeItWrites_WritesNothing(bool whileAsking)
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                rules.Add(Rule("/one"));
                AutoResponderView view = Show(window, rules);
                void ShowOtherRules()
                {
                    view.Rules = new AutoResponderRules();
                    view.Rules = rules;
                }

                int asked = 0;
                int published = 0;
                view.ChooseSaveFile = () =>
                {
                    if (!whileAsking) ShowOtherRules();
                    return @"C:\rules.json";
                };
                view.ConfirmSave = (_, _) =>
                {
                    asked++;
                    if (whileAsking) ShowOtherRules();
                    return true;
                };
                view.PublishRuleFile = (_, _, _) =>
                {
                    published++;
                    return PrivateFilePublication.Published;
                };

                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal(whileAsking ? 1 : 0, asked);
                Assert.Equal(0, published);
                Assert.Empty(Find<TextBlock>(view, "NoticeText").Text);
            });
        }

        // Save then says why it cannot save before it asks for a file.
        [Fact]
        public void AddRulesFromSessions_SaysWhenTheRulesNoLongerFitInARuleFile()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                AutoResponderView view = Show(window, rules);
                var notice = Find<TextBlock>(view, "NoticeText");
                int chooses = 0;
                view.ChooseSaveFile = () =>
                {
                    chooses++;
                    return null;
                };
                ProxyConnectionModel[] sessions = Enumerable.Range(1, 4)
                    .Select(number => new ProxyConnectionModel(number, "200", DateTime.Now, TimeSpan.Zero, "https", "example.com",
                        "GET", "/large" + number, $"GET /large{number} HTTP/1.1\r\n", Array.Empty<byte>(),
                        "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 1048576\r\n\r\n",
                        new byte[1024 * 1024], "127.0.0.1"))
                    .ToArray();

                WpfTestHost.Complete(view.AddRulesFromSessionsAsync(sessions), Patience);
                Assert.Equal(4, rules.Items.Count);
                Assert.Equal(
                    "Added 4 rules, turned off. Review each rule's URL, headers and body for private data, then turn it on. " + RulesTooLarge,
                    notice.Text);

                WpfTestHost.Complete(view.SaveAsync(), Patience);
                Assert.Equal(
                    "Not saved: the rules would make a file larger than 4 MiB, the most that Load rules and the command line read. Remove rules or make their bodies smaller, then save again.",
                    notice.Text);
                Assert.Equal(0, chooses);
            });
        }

        // Checked off the UI thread; said only if nothing changed the rules or notice and the view shows the same rules.
        [Theory]
        [InlineData("nothing")]
        [InlineData("rules")]
        [InlineData("notice")]
        [InlineData("view")]
        public void AddRulesFromSessions_SaysTheRulesDoNotFit_OnlyWhileTheyAndTheNoticeAreUnchanged(string change)
        {
            application.Run(window =>
            {
                const string Added = "Added one rule, turned off. Review its URL, headers and body for private data, then turn it on.";
                var rules = new AutoResponderRules();
                AutoResponderView view = Show(window, rules);
                var notice = Find<TextBlock>(view, "NoticeText");
                using var began = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                view.FitsRuleFile = _ =>
                {
                    began.Set();
                    release.Wait(Patience);
                    return false;
                };

                Task adding = view.AddRulesFromSessionsAsync(new[] { Session(1, "/one") });
                PumpUntil(() => began.IsSet);
                Assert.Equal(Added, notice.Text);
                switch (change)
                {
                    case "rules":
                        rules.Add(Rule("/other"));
                        break;
                    case "notice":
                        Find<TextBox>(view, "DelayBox").Text = "x";
                        Click(view, "AddButton");
                        break;
                    case "view":
                        view.Rules = new AutoResponderRules();
                        break;
                }

                release.Set();
                WpfTestHost.Complete(adding, Patience);
                Assert.Equal(
                    change switch
                    {
                        "nothing" => Added + " " + RulesTooLarge,
                        "rules" => Added,
                        "notice" => "Response status and delay must be whole numbers.",
                        _ => string.Empty,
                    },
                    notice.Text);
            });
        }

        private static OperationResult<AutoResponderRuleSet> Loaded(string path) =>
            OperationResult<AutoResponderRuleSet>.Success(new AutoResponderRuleSet(new[] { Rule(path) }));
    }
}
