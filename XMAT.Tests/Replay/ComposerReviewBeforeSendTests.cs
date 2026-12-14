// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using FrozenSend = XMAT.WebServiceCapture.RequestComposerWindow.FrozenSend;
using PlanQuestion = XMAT.WebServiceCapture.RequestComposerWindow.PlanQuestion;
using SendCheck = XMAT.WebServiceCapture.RequestComposerWindow.SendCheck;

namespace XMAT.Tests.Replay
{
    // Review before send (the Send options item, Shift+Send by mouse or keyboard, Ctrl+Shift+Enter) checks as Send does,
    // then always asks one question warning about each risk in the plan, and Yes sends exactly that plan. Repeats and
    // re-entrant invocations start nothing. Servers are loopback; the wording checks' descriptors are never contacted.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class ComposerReviewBeforeSendTests
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        private const ModifierKeys Shortcut = ModifierKeys.Control | ModifierKeys.Shift;

        private readonly CaptureUiApplicationFixture _application;

        public ComposerReviewBeforeSendTests(CaptureUiApplicationFixture application)
        {
            _application = application;
        }

        static ComposerReviewBeforeSendTests()
        {
            Localization.LoadLanguage("en-us");
        }

        // With what it checked (request, route, HTTP version, redirects, body, timeout and response limit) and no warning;
        // Cancel sends nothing and leaves the request, status and controls as they were.
        [Theory]
        [InlineData("menu")]
        [InlineData("shift-click")]
        [InlineData("shortcut")]
        public Task ASafeGet_IsReviewedFromEachEntryPoint_AndCancelSendsNothing(string entry) => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = RequestComposerWindow.ForNewRequest(client, message =>
            {
                questions.Add(message);
                asked.TrySetResult();
                return false;
            });
            window.ReadModifiers = () => entry switch
            {
                "shift-click" => ModifierKeys.Shift,
                "shortcut" => Shortcut,
                _ => ModifierKeys.None,
            };
            try
            {
                ShowOffscreen(window);
                string url = server.Origin + "/item?q=1";
                TextBox urlBox = Find<TextBox>(window, "UrlBox");
                urlBox.Text = url;
                string shown = Status(window);

                switch (entry)
                {
                    case "menu":
                        Button options = Find<Button>(window, "SendOptionsButton");
                        ContextMenu menu = Find<ContextMenu>(window, "SendOptionsMenu");
                        Assert.Equal(Words("COMPOSER_SEND_OPTIONS"), AutomationProperties.GetName(options));
                        Assert.Equal(Words("COMPOSER_SEND_OPTIONS"), options.ToolTip);
                        Assert.Equal(Words("COMPOSER_SEND_OPTIONS"), AutomationProperties.GetName(menu));
                        options.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Assert.True(menu.IsOpen);
                        Assert.Same(options, menu.PlacementTarget);
                        MenuItem item = ReviewItem(window);
                        Assert.Equal(Words("COMPOSER_REVIEW_BEFORE_SEND"), item.Header);
                        Assert.Equal(
                            ReviewShortcut,
                            UIElementAutomationPeer.CreatePeerForElement(item).GetAcceleratorKey());
                        Assert.Equal(Words("COMPOSER_REVIEW_BEFORE_SEND_HINT"), AutomationProperties.GetHelpText(item));
                        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        menu.IsOpen = false;
                        break;
                    case "shift-click":
                        Find<Button>(window, "SendButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        break;
                    default:
                        Assert.True(PreviewKeyDown(urlBox, Key.Enter));
                        break;
                }

                await asked.Task.WaitAsync(Patience);
                WpfTestHost.Pump();

                Assert.Equal(
                    string.Join(
                        "\n\n",
                        Words("COMPOSER_REVIEW_SEND", "GET", url),
                        Details(Words("COMPOSER_HTTP_VERSION_AUTO"), direct: true, Words("COMPOSER_REVIEW_BODY_NONE")),
                        Words("COMPOSER_REVIEW_QUESTION")),
                    Assert.Single(questions));
                Assert.Equal(0, server.Connections);
                Assert.Equal(url, urlBox.Text);
                Assert.Equal(shown, Status(window));
                Assert.True(Find<Grid>(window, "RequestEditor").IsEnabled);
                Assert.True(Find<Button>(window, "SendButton").IsEnabled);
                Assert.True(Find<Button>(window, "SendOptionsButton").IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });

        // Space on the focused Send is Send, with Shift Review before send; a safe GET without Shift sends at once.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task SpaceOnTheFocusedSendButton_ReviewsOnlyWithShiftHeld(bool shift) => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(client, Answer(questions, false));
            window.ReadModifiers = () => shift ? ModifierKeys.Shift : ModifierKeys.None;
            try
            {
                ShowOffscreen(window);
                string url = server.Origin + "/space";
                Find<TextBox>(window, "UrlBox").Text = url;
                Button send = Find<Button>(window, "SendButton");
                Assert.True(send.Focus());

                PressAndRelease(send, Key.Space);

                if (shift)
                {
                    await WaitUntilAsync(() => questions.Count == 1 && send.IsEnabled);
                    WpfTestHost.Pump();
                    Assert.StartsWith(
                        Words("COMPOSER_REVIEW_SEND", "GET", url) + "\n\n",
                        Assert.Single(questions),
                        StringComparison.Ordinal);
                    Assert.Equal(0, server.Connections);
                }
                else
                {
                    await WaitUntilAsync(() => window.LastResult != null);
                    Assert.Empty(questions);
                    Assert.Equal(new[] { "/space" }, server.Requests.Select(request => request.Target));
                }
            }
            finally
            {
                window.Close();
            }
        });

        // Space opens the menu in the look's style and Down reaches Review before send; Esc closes it back to the button,
        // asking nothing, and Enter asks the one review. The button and the item keep their names and help.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task SendOptions_OpensMovesAndCloses_FromTheKeyboard(bool newLook) => _application.RunAsync(async () =>
        {
            bool previousLook = LookState.Current.IsNewLook;
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            RequestComposerWindow window = null;
            ContextMenu menu = null;
            try
            {
                LookState.Current.IsNewLook = newLook;
                ResourceDictionary look = ThemeManager.CreateLook(newLook);
                ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                window = RequestComposerWindow.ForNewRequest(client, Answer(questions, false));
                window.Resources.MergedDictionaries.Add(look);
                ShowOffscreen(window);
                Find<TextBox>(window, "UrlBox").Text = server.Origin + "/menu";
                Button options = Find<Button>(window, "SendOptionsButton");
                menu = Find<ContextMenu>(window, "SendOptionsMenu");
                MenuItem item = ReviewItem(window);
                Assert.True(options.IsTabStop);
                Assert.Equal(Words("COMPOSER_SEND_OPTIONS"), UIElementAutomationPeer.CreatePeerForElement(options).GetName());

                foreach (bool choose in new[] { false, true })
                {
                    Assert.True(options.Focus());
                    PressAndRelease(options, Key.Space);
                    await WaitUntilAsync(() => menu.IsOpen && PresentationSource.FromVisual(menu) != null);
                    Assert.Same(options, menu.PlacementTarget);
                    if (newLook)
                    {
                        Assert.Same(menu.FindResource(GroupedMenu.SurfaceStyleKey), menu.Style);
                    }

                    Press(menu, Key.Down);
                    Assert.Same(item, Keyboard.FocusedElement);
                    Assert.Equal(
                        Words("COMPOSER_REVIEW_BEFORE_SEND_HINT"),
                        UIElementAutomationPeer.CreatePeerForElement(item).GetHelpText());

                    Press(item, choose ? Key.Enter : Key.Escape);
                    await WaitUntilAsync(() => !menu.IsOpen);
                    if (choose)
                    {
                        await WaitUntilAsync(() => questions.Count == 1 && options.IsEnabled);
                    }
                    else
                    {
                        WpfTestHost.Pump();
                        Assert.True(options.IsKeyboardFocused);
                        Assert.Empty(questions);
                    }
                }

                WpfTestHost.Pump();
                Assert.Single(questions);
                Assert.Equal(0, server.Connections);
            }
            finally
            {
                if (menu != null)
                {
                    menu.IsOpen = false;
                }

                window?.Close();
                LookState.Current.IsNewLook = previousLook;
            }
        });

        // The look can change while the composer is open: the shortcut is under the item in the new look, beside it in the
        // original, never both; the item keeps its name, help and shortcut for assistive technology.
        [Fact]
        public Task SendOptions_TakesTheLookItOpensIn_FromItsButtonOrTheMenuKey() => _application.RunAsync(async () =>
        {
            bool previousLook = LookState.Current.IsNewLook;
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            RequestComposerWindow window = null;
            ContextMenu menu = null;
            try
            {
                LookState.Current.IsNewLook = true;
                ResourceDictionary look = Look(newLook: true);
                window = RequestComposerWindow.ForNewRequest(client, Answer(questions, false));
                window.Resources.MergedDictionaries.Add(look);
                ShowSized(window, 1120, 760);
                string url = server.Origin + "/looks";
                Find<TextBox>(window, "UrlBox").Text = url;
                Button options = Find<Button>(window, "SendOptionsButton");
                menu = Find<ContextMenu>(window, "SendOptionsMenu");
                MenuItem item = ReviewItem(window);
                bool[] looks = { true, false, true };
                for (int step = 0; step < looks.Length; step++)
                {
                    bool newLook = looks[step];
                    if (newLook != LookState.Current.IsNewLook)
                    {
                        // As MainWindow changes the look: the other look's resources replace this one's.
                        LookState.Current.IsNewLook = newLook;
                        window.Resources.MergedDictionaries.Remove(look);
                        look = Look(newLook);
                        window.Resources.MergedDictionaries.Add(look);
                        WpfTestHost.Pump();
                    }

                    foreach (bool menuKey in step % 2 == 0 ? new[] { false, true } : new[] { true, false })
                    {
                        await OpenSendOptionsAsync(options, menu, menuKey);
                        AssertReadable(menu, item, newLook);
                        if (newLook)
                        {
                            Assert.Same(menu.FindResource(GroupedMenu.SurfaceStyleKey), menu.Style);
                        }

                        Assert.Equal(newLook ? string.Empty : ReviewShortcut, item.InputGestureText);
                        Assert.Equal(newLook ? ReviewShortcut : null, MenuRow.GetDescription(item));
                        AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(item);
                        Assert.Equal(Shown(Words("COMPOSER_REVIEW_BEFORE_SEND")), peer.GetName());
                        Assert.Equal(Words("COMPOSER_REVIEW_BEFORE_SEND_HINT"), peer.GetHelpText());
                        Assert.Equal(ReviewShortcut, peer.GetAcceleratorKey());
                        await MoveToTheItemAndEscapeAsync(options, menu, item);
                    }
                }

                Assert.Empty(questions);
                await OpenSendOptionsAsync(options, menu, menuKey: true);
                Press(menu, Key.Down);
                Press(item, Key.Enter);
                await WaitUntilAsync(() => questions.Count == 1 && options.IsEnabled);
                WpfTestHost.Pump();
                Assert.StartsWith(
                    Words("COMPOSER_REVIEW_SEND", "GET", url) + "\n\n",
                    Assert.Single(questions),
                    StringComparison.Ordinal);
                Assert.Equal(0, server.Connections);
            }
            finally
            {
                if (menu != null)
                {
                    menu.IsOpen = false;
                }

                window?.Close();
                LookState.Current.IsNewLook = previousLook;
            }
        });

        // New-look text at 225%, 1024 x 768 and 800 x 550 (Raw mode, long status): the item and shortcut show whole.
        [Theory]
        [InlineData(1024, 768, false)]
        [InlineData(800, 550, true)]
        public Task SendOptions_ShowsAllOfReviewBeforeSend_At225PercentText(int width, int height, bool raw) =>
            _application.RunAsync(async () =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
                using var client = new RequestReplayClient();
                var questions = new List<string>();
                RequestComposerWindow window = null;
                ContextMenu menu = null;
                try
                {
                    LookState.Current.IsNewLook = true;
                    ResourceDictionary look = Look(newLook: true, highContrast: true);
                    double fontSize = (double)look["BaseFontSize"] * 2.25;
                    TextScale.Apply(look, 2.25);
                    window = RequestComposerWindow.ForNewRequest(client, Answer(questions, false));
                    window.Resources.MergedDictionaries.Add(look);
                    ShowSized(window, width, height);
                    Find<TextBox>(window, "UrlBox").Text = server.Origin + "/large";
                    if (raw)
                    {
                        await window.SwitchModeAsync().WaitAsync(Patience);
                        Assert.Equal(RequestComposerWindow.ComposerMode.Raw, window.Mode);
                        Find<TextBox>(window, "RawHeadBox").Text =
                            "GET /" + new string('x', 1000) + " HTTP/1.1\r\nX-Test: " + new string('y', 1000);
                        Find<TextBlock>(window, "StatusText").Text =
                            string.Join(" ", Enumerable.Repeat("Long Raw status detail.", 30));
                        WpfTestHost.Pump();
                    }

                    Button options = Find<Button>(window, "SendOptionsButton");
                    menu = Find<ContextMenu>(window, "SendOptionsMenu");
                    MenuItem item = ReviewItem(window);
                    foreach (bool menuKey in new[] { false, true })
                    {
                        await OpenSendOptionsAsync(options, menu, menuKey);
                        TextBlock label = AssertReadable(menu, item, newLook: true);
                        Assert.Equal(fontSize, label.FontSize, 3);
                        await MoveToTheItemAndEscapeAsync(options, menu, item);
                    }

                    Assert.Empty(questions);
                    Assert.Equal(0, server.Connections);
                }
                finally
                {
                    if (menu != null)
                    {
                        menu.IsOpen = false;
                    }

                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }
            });

        // The composer-owned shared message window: Send request (or Send requests), then the default Cancel, which Esc and
        // closing also answer; the action is red when it may change data, and declining sends nothing.
        [Theory]
        [InlineData(false, "GET", "escape")]
        [InlineData(true, "GET", "close")]
        [InlineData(false, "POST", "cancel")]
        [InlineData(true, "GET", "send")]
        public Task TheNewLookReview_IsTheMessageWindow_WithItsLabelsAndDecline(bool sequence, string method, string answer) =>
            _application.RunAsync(async () =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                Func<MessageWindow, MessageBoxResult> previousModal = MessageWindow.ShowModal;
                var previousNative = MessageWindow.ShowInWindows;
                var spacing = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/XboxMultiplayerAnalysisTool;component/Styles/Spacing.xaml"),
                };
                await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
                using var client = new RequestReplayClient();
                RequestComposerWindow window = null;
                MessageWindow shown = null;
                int native = 0;
                (string Label, MessageBoxResult Result)[] choices = null;
                MessageBoxResult defaultAnswer = MessageBoxResult.None;
                MessageBoxResult escapeAnswer = MessageBoxResult.None;
                bool focused = false;
                bool danger = false;
                bool closed = false;
                try
                {
                    LookState.Current.IsNewLook = true;
                    Application.Current.Resources.MergedDictionaries.Add(spacing);
                    // Questions the new look can't show fall back to the Windows message box: answered No and counted.
                    MessageWindow.ShowInWindows = (_, _, _, _, _, _) =>
                    {
                        native++;
                        return MessageBoxResult.No;
                    };
                    // Shown off screen unfocused and answered as the user would; nothing throws, so it never falls back.
                    MessageWindow.ShowModal = dialog =>
                    {
                        shown = dialog;
                        ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
                        ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
                        dialog.Resources.MergedDictionaries.Add(look);
                        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                        dialog.Left = -12000;
                        dialog.Top = -12000;
                        dialog.ShowActivated = false;
                        dialog.Show();
                        WpfTestHost.Pump();
                        choices = dialog.Choices.Select(choice => (choice.Label, choice.Result)).ToArray();
                        defaultAnswer = dialog.Choices.Single(choice => choice.Button.IsDefault).Result;
                        focused = ReferenceEquals(dialog.DefaultButton, FocusManager.GetFocusedElement(dialog));
                        escapeAnswer = dialog.EscapeResult;
                        danger = ReferenceEquals(
                            dialog.Panel.ConfirmButton.Style, dialog.TryFindResource("DangerButtonStyle"));
                        switch (answer)
                        {
                            case "escape":
                                dialog.RaiseEvent(new KeyEventArgs(
                                    Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, Key.Escape)
                                {
                                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                                });
                                break;
                            case "close":
                                dialog.Close();
                                break;
                            case "cancel":
                                dialog.Choices[1].Button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                break;
                            default:
                                dialog.Choices[0].Button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                break;
                        }

                        WpfTestHost.Pump();
                        closed = !dialog.IsVisible;
                        return dialog.Result;
                    };
                    window = RequestComposerWindow.ForNewRequest(client);
                    window.ChooseSequence = () => "1-2";
                    ShowOffscreen(window);
                    string url = server.Origin + (sequence ? "/n/#" : "/one");
                    Find<TextBox>(window, "MethodBox").Text = method;
                    Find<TextBox>(window, "UrlBox").Text = url;

                    await window.ReviewBeforeSendAsync();

                    Assert.NotNull(shown);
                    Assert.Equal(0, native);
                    Assert.Same(window, shown.Owner);
                    Assert.Equal(window.Title, shown.Caption);
                    Assert.StartsWith(
                        (sequence
                            ? Words("COMPOSER_REVIEW_SEQUENCE", 2, method, "1", "2", url)
                            : Words("COMPOSER_REVIEW_SEND", method, url)) + "\n\n",
                        shown.Message,
                        StringComparison.Ordinal);
                    Assert.Equal(
                        new[]
                        {
                            (Words(sequence ? "COMPOSER_CONFIRM_SEQUENCE_ACTION" : "COMPOSER_CONFIRM_ACTION"),
                                MessageBoxResult.Yes),
                            (Words("CANCEL"), MessageBoxResult.No),
                        },
                        choices);
                    Assert.Equal(MessageBoxResult.No, defaultAnswer);
                    Assert.True(focused);
                    Assert.Equal(MessageBoxResult.No, escapeAnswer);
                    Assert.Equal(method == "POST", danger);
                    Assert.True(closed);
                    if (answer == "send")
                    {
                        Assert.Equal(MessageBoxResult.Yes, shown.Result);
                        Assert.Equal(new[] { "/n/1", "/n/2" }, server.Requests.Select(request => request.Target));
                    }
                    else
                    {
                        Assert.Equal(MessageBoxResult.No, shown.Result);
                        Assert.Equal(0, server.Connections);
                        Assert.Equal(url, Find<TextBox>(window, "UrlBox").Text);
                    }
                }
                finally
                {
                    MessageWindow.ShowModal = previousModal;
                    MessageWindow.ShowInWindows = previousNative;
                    if (shown?.IsVisible == true)
                    {
                        shown.Close();
                    }

                    window?.Close();
                    Application.Current.Resources.MergedDictionaries.Remove(spacing);
                    LookState.Current.IsNewLook = previousLook;
                }
            });

        // Owned by and titled as the composer, with Yes, No and a warning; the new look's window never shows.
        [Fact]
        public Task TheOriginalLookReview_IsTheWindowsMessageBox_WithNoAsItsDefault() => _application.RunAsync(async () =>
        {
            bool previousLook = LookState.Current.IsNewLook;
            Func<MessageWindow, MessageBoxResult> previousModal = MessageWindow.ShowModal;
            var previousNative = MessageWindow.ShowInWindows;
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            RequestComposerWindow window = null;
            var asked = new List<(Window Owner, string Text, string Caption, MessageBoxButton Buttons,
                MessageBoxImage Icon, MessageBoxResult Default)>();
            int newLookShown = 0;
            try
            {
                LookState.Current.IsNewLook = false;
                MessageWindow.ShowModal = _ =>
                {
                    newLookShown++;
                    return MessageBoxResult.No;
                };
                MessageWindow.ShowInWindows = (owner, text, caption, buttons, icon, defaultResult) =>
                {
                    asked.Add((owner, text, caption, buttons, icon, defaultResult));
                    return MessageBoxResult.No;
                };
                window = RequestComposerWindow.ForNewRequest(client);
                ShowOffscreen(window);
                string url = server.Origin + "/original";
                Find<TextBox>(window, "UrlBox").Text = url;

                await window.ReviewBeforeSendAsync();

                var question = Assert.Single(asked);
                Assert.Same(window, question.Owner);
                Assert.Equal(window.Title, question.Caption);
                Assert.StartsWith(
                    Words("COMPOSER_REVIEW_SEND", "GET", url) + "\n\n", question.Text, StringComparison.Ordinal);
                Assert.Equal(
                    (MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No),
                    (question.Buttons, question.Icon, question.Default));
                Assert.Equal(0, newLookShown);
                Assert.Equal(0, server.Connections);
                Assert.Equal(url, Find<TextBox>(window, "UrlBox").Text);
            }
            finally
            {
                MessageWindow.ShowModal = previousModal;
                MessageWindow.ShowInWindows = previousNative;
                window?.Close();
                LookState.Current.IsNewLook = previousLook;
            }
        });

        // Read as it comes: Shift released during the check still reviews, and Shift pressed during a plain Send's check
        // asks nothing; either way the request is sent once.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ModifiersChangedWhileChecking_KeepWhatTheClickAskedFor(bool shiftAtClick) => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(client, Answer(questions, true));
            ModifierKeys held = shiftAtClick ? ModifierKeys.Shift : ModifierKeys.None;
            window.ReadModifiers = () => held;
            var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            window.PrepareSend = (send, token) =>
            {
                checking.TrySetResult();
                release.Wait(Patience);
                return RequestComposerWindow.CheckSend(send, client, token);
            };
            try
            {
                string url = server.Origin + "/clicked";
                Find<TextBox>(window, "UrlBox").Text = url;

                Find<Button>(window, "SendButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await checking.Task.WaitAsync(Patience);
                held = shiftAtClick ? ModifierKeys.None : Shortcut;
                release.Set();
                await WaitUntilAsync(() => window.LastResult != null);

                if (shiftAtClick)
                {
                    Assert.StartsWith(
                        Words("COMPOSER_REVIEW_SEND", "GET", url) + "\n\n",
                        Assert.Single(questions),
                        StringComparison.Ordinal);
                }
                else
                {
                    Assert.Empty(questions);
                }

                Assert.Equal(new[] { "/clicked" }, server.Requests.Select(request => request.Target));
            }
            finally
            {
                release.Set();
                window.Close();
            }
        });

        // Repeats, new presses, Shift+Send or the menu while checked, asked or sent start nothing; the window takes them.
        // Enter alone or with other modifiers, or taken by an input method or dead key, is left to the focused control.
        [Fact]
        public Task HoldingTheShortcut_ReviewsAndSendsOnce() => _application.RunAsync(async () =>
        {
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var respond = new ManualResetEventSlim();
            await using var server = new LoopbackHttpServer(_ =>
            {
                arrived.TrySetResult();
                respond.Wait(Patience);
                return LoopbackResponse.Ok();
            });
            using var client = new RequestReplayClient();
            RequestComposerWindow window = null;
            TextBox url = null;
            var questions = new List<string>();
            bool takenWhileAsked = false;
            window = RequestComposerWindow.ForNewRequest(client, message =>
            {
                questions.Add(message);
                takenWhileAsked = PreviewKeyDown(url, Key.Enter);
                ReviewItem(window).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                return true;
            });
            ModifierKeys held = ModifierKeys.None;
            window.ReadModifiers = () => held;
            int checks = 0;
            var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            window.PrepareSend = (send, token) =>
            {
                Interlocked.Increment(ref checks);
                checking.TrySetResult();
                release.Wait(Patience);
                return RequestComposerWindow.CheckSend(send, client, token);
            };
            try
            {
                ShowOffscreen(window);
                url = Find<TextBox>(window, "UrlBox");
                url.Text = server.Origin + "/held";
                foreach ((ModifierKeys modifiers, string mark) in new (ModifierKeys, string)[]
                {
                    (ModifierKeys.None, null),
                    (ModifierKeys.Shift, null),
                    (ModifierKeys.Control, null),
                    (Shortcut | ModifierKeys.Alt, null),
                    (Shortcut, "MarkImeProcessed"),
                    (Shortcut, "MarkDeadCharProcessed"),
                })
                {
                    held = modifiers;
                    Assert.False(PreviewKeyDown(window, Key.Enter, mark), $"{modifiers} {mark}");
                }

                WpfTestHost.Pump();
                Assert.Equal(0, Volatile.Read(ref checks));

                held = Shortcut;
                Assert.True(PreviewKeyDown(url, Key.Enter));
                await checking.Task.WaitAsync(Patience);
                for (int repeat = 0; repeat < 3; repeat++)
                {
                    Assert.True(PreviewKeyDown(url, Key.Enter, repeat: true));
                }

                Assert.True(PreviewKeyDown(url, Key.Enter));
                Assert.False(Find<Button>(window, "SendButton").IsEnabled);
                Assert.False(Find<Button>(window, "SendOptionsButton").IsEnabled);
                Find<Button>(window, "SendButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                ReviewItem(window).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                release.Set();
                await arrived.Task.WaitAsync(Patience);
                Assert.True(PreviewKeyDown(url, Key.Enter, repeat: true));
                Assert.True(PreviewKeyDown(url, Key.Enter));
                ReviewItem(window).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                respond.Set();
                await WaitUntilAsync(() => window.LastResult != null);
                for (int repeat = 0; repeat < 3; repeat++)
                {
                    Assert.True(PreviewKeyDown(url, Key.Enter, repeat: true));
                }

                WpfTestHost.Pump();

                Assert.True(takenWhileAsked);
                Assert.Equal(1, Volatile.Read(ref checks));
                Assert.Single(questions);
                Assert.Single(server.Requests);
            }
            finally
            {
                release.Set();
                respond.Set();
                window.Close();
            }
        });

        // From start to completion (TextCompositionManager) Ctrl+Shift+Enter stays the editor's and queues nothing; a fresh
        // press after completion reviews once, and a composition abandoned by a focus move holds the shortcut no longer.
        [Fact]
        public Task ACompositionInProgress_KeepsCtrlShiftEnter_UntilItCompletes() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(client, Answer(questions, false));
            window.ReadModifiers = () => Shortcut;
            int checks = 0;
            window.PrepareSend = (send, token) =>
            {
                Interlocked.Increment(ref checks);
                return RequestComposerWindow.CheckSend(send, client, token);
            };
            TextComposition composition = null;
            int starts = 0;
            int updates = 0;
            int completions = 0;
            TextCompositionEventHandler started = (_, e) =>
            {
                if (ReferenceEquals(e.TextComposition, composition))
                {
                    starts++;
                }
            };
            TextCompositionEventHandler updated = (_, e) =>
            {
                if (ReferenceEquals(e.TextComposition, composition))
                {
                    updates++;
                }
            };
            TextCompositionEventHandler completed = (_, e) =>
            {
                if (ReferenceEquals(e.TextComposition, composition))
                {
                    completions++;
                }
            };
            window.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, started, true);
            window.AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, updated, true);
            window.AddHandler(TextCompositionManager.PreviewTextInputEvent, completed, true);
            try
            {
                ShowOffscreen(window);
                Find<TextBox>(window, "UrlBox").Text = server.Origin + "/composed";
                TextBox body = Find<TextBox>(window, "BodyBox");
                Button send = Find<Button>(window, "SendButton");
                Assert.True(body.AcceptsReturn);
                Assert.True(body.Focus());
                string shown = Status(window);

                composition = new TextComposition(InputManager.Current, body, "synthetic", TextCompositionAutoComplete.Off);
                TextCompositionManager.StartComposition(composition);
                TextCompositionManager.UpdateComposition(composition);
                Assert.Equal((1, 1, 0), (starts, updates, completions));

                Assert.False(PreviewKeyDown(body, Key.Enter));
                Assert.False(PreviewKeyDown(body, Key.Enter, repeat: true));
                WpfTestHost.Pump();

                Assert.Equal((1, 1, 0), (starts, updates, completions));
                Assert.True(send.IsEnabled);
                Assert.Equal(shown, Status(window));

                TextCompositionManager.CompleteComposition(composition);
                WpfTestHost.Pump();

                Assert.Equal(1, completions);
                Assert.Equal(0, Volatile.Read(ref checks));
                Assert.Empty(questions);

                Assert.True(PreviewKeyDown(body, Key.Enter));
                await WaitUntilAsync(() => questions.Count == 1 && send.IsEnabled);
                Assert.Equal(1, Volatile.Read(ref checks));

                Assert.True(body.Focus());
                composition = new TextComposition(InputManager.Current, body, "abandoned", TextCompositionAutoComplete.Off);
                starts = updates = completions = 0;
                TextCompositionManager.StartComposition(composition);
                Assert.Equal(1, starts);
                Assert.False(PreviewKeyDown(body, Key.Enter));
                TextBox urlBox = Find<TextBox>(window, "UrlBox");
                Assert.True(urlBox.Focus());
                Assert.True(PreviewKeyDown(urlBox, Key.Enter));
                await WaitUntilAsync(() => questions.Count == 2 && send.IsEnabled);

                Assert.Equal(0, completions);
                Assert.Equal(2, Volatile.Read(ref checks));
                Assert.Equal(0, server.Connections);
            }
            finally
            {
                if (composition != null && completions == 0)
                {
                    TextCompositionManager.CompleteComposition(composition);
                }

                window.RemoveHandler(TextCompositionManager.PreviewTextInputStartEvent, started);
                window.RemoveHandler(TextCompositionManager.PreviewTextInputUpdateEvent, updated);
                window.RemoveHandler(TextCompositionManager.PreviewTextInputEvent, completed);
                window.Close();
            }
        });

        // The question shows no header or body; Yes sends the checked body bytes, whatever is edited meanwhile.
        [Fact]
        public Task AReviewedPost_IsWarnedOnlyThatItMayChangeData_AndSendsTheCheckedRequest() => _application.RunAsync(async () =>
        {
            const string body = "\u00e9\u20ac\U0001F600";
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            RequestComposerWindow window = null;
            window = RequestComposerWindow.ForNewRequest(client, message =>
            {
                questions.Add(message);
                Find<TextBox>(window, "MethodBox").Text = "DELETE";
                Find<TextBox>(window, "UrlBox").Text = server.Origin + "/edited";
                Find<TextBox>(window, "BodyBox").Text = "edited";
                return true;
            });
            try
            {
                string url = server.Origin + "/reviewed";
                Find<TextBox>(window, "MethodBox").Text = "POST";
                Find<TextBox>(window, "UrlBox").Text = url;
                Find<TextBox>(window, "HeadersBox").Text = "X-Review-Canary: header-canary";
                Find<TextBox>(window, "BodyBox").Text = body;

                await window.ReviewBeforeSendAsync();

                string question = Assert.Single(questions);
                Assert.Equal(
                    string.Join(
                        "\n\n",
                        Words("COMPOSER_REVIEW_SEND", "POST", url),
                        Words("COMPOSER_REVIEW_UNSAFE") + " " + Words("COMPOSER_REVIEW_CANNOT_UNDO"),
                        Details(Words("COMPOSER_HTTP_VERSION_AUTO"), direct: true, Words("COMPOSER_REVIEW_BODY_TEXT", 9L)),
                        Words("COMPOSER_REVIEW_QUESTION")),
                    question);
                Assert.DoesNotContain(Words("COMPOSER_REVIEW_ORIGIN"), question, StringComparison.Ordinal);
                Assert.DoesNotContain("header-canary", question, StringComparison.Ordinal);
                Assert.DoesNotContain(body, question, StringComparison.Ordinal);
                LoopbackRequest sent = Assert.Single(server.Requests);
                Assert.Equal(("POST", "/reviewed"), (sent.Method, sent.Target));
                Assert.Equal(Encoding.UTF8.GetBytes(body), sent.Body);
                Assert.Equal(9, sent.Body.Length);
                Assert.Equal("edited", Find<TextBox>(window, "BodyBox").Text);
            }
            finally
            {
                window.Close();
            }
        });

        // A GET changes no data, so there is no word of that or of undoing it; No sends nothing.
        [Fact]
        public Task ACapturedGetMovedToAnotherOrigin_IsWarnedOnlyAboutTheOrigin() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            var window = new RequestComposerWindow(Capture(9, "/items"), client, Answer(questions, false));
            try
            {
                string url = server.Origin + "/items";
                Find<TextBox>(window, "UrlBox").Text = url;

                await window.ReviewBeforeSendAsync();

                string question = Assert.Single(questions);
                Assert.Equal(
                    string.Join(
                        "\n\n",
                        Words("COMPOSER_REVIEW_SEND", "GET", url),
                        Words("COMPOSER_REVIEW_ORIGIN"),
                        Details(Words("COMPOSER_HTTP_VERSION_AUTO"), direct: true, Words("COMPOSER_REVIEW_BODY_NONE")),
                        Words("COMPOSER_REVIEW_QUESTION")),
                    question);
                Assert.DoesNotContain(Words("COMPOSER_REVIEW_UNSAFE"), question, StringComparison.Ordinal);
                Assert.DoesNotContain(Words("COMPOSER_REVIEW_CANNOT_UNDO"), question, StringComparison.Ordinal);
                Assert.Equal(0, server.Connections);
            }
            finally
            {
                window.Close();
            }
        });

        // In one paragraph: data may change or be deleted, then once that cancelling can't undo it, then that the supplied
        // headers and body would go to another origin. A plan with neither has no warning.
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, true)]
        public void TheReview_WarnsAboutEachRiskThatThePlanHas_AndNoOther(bool unsafeMethod, bool changesOrigin, bool sequence)
        {
            Assert.True(ReplaySequence.TryParse("1-3", out ReplaySequence numbers));
            var plan = new ReplayPlanPreview(
                new RequestReplayDraft { Method = unsafeMethod ? "POST" : "GET", Url = "http://127.0.0.1:9/n/#" },
                sequence ? numbers : null,
                sequence ? 3 : 1,
                unsafeMethod,
                changesOrigin,
                new ReplayTransportOptions());
            var question = new PlanQuestion(
                "shown method", "shown URL", "1", "3", null, null, null, null, null, null, "shown body");
            string undo = Words("COMPOSER_REVIEW_CANNOT_UNDO");
            string risks = string.Join(
                " ",
                new[]
                {
                    unsafeMethod ? Words(sequence ? "COMPOSER_REVIEW_UNSAFE_SEQUENCE" : "COMPOSER_REVIEW_UNSAFE") : null,
                    unsafeMethod ? undo : null,
                    changesOrigin ? Words(sequence ? "COMPOSER_REVIEW_ORIGIN_SEQUENCE" : "COMPOSER_REVIEW_ORIGIN") : null,
                }.Where(sentence => sentence != null));

            string review = RequestComposerWindow.ReviewMessage(plan, 0, question);

            Assert.Equal(
                string.Join(
                    "\n\n",
                    new[]
                    {
                        sequence
                            ? Words("COMPOSER_REVIEW_SEQUENCE", 3, "shown method", "1", "3", "shown URL")
                            : Words("COMPOSER_REVIEW_SEND", "shown method", "shown URL"),
                        risks.Length == 0 ? null : risks,
                        Details(Words("COMPOSER_HTTP_VERSION_AUTO"), direct: true, "shown body"),
                        Words(sequence ? "COMPOSER_REVIEW_QUESTION_SEQUENCE" : "COMPOSER_REVIEW_QUESTION"),
                    }.Where(paragraph => paragraph != null)),
                review);
            Assert.Equal(unsafeMethod ? 1 : 0, Occurrences(review, undo));
            foreach (string key in new[] { "COMPOSER_REVIEW_UNSAFE", "COMPOSER_REVIEW_UNSAFE_SEQUENCE" })
            {
                Assert.Equal(unsafeMethod && key.EndsWith("_SEQUENCE", StringComparison.Ordinal) == sequence ? 1 : 0,
                    Occurrences(review, Words(key)));
            }

            foreach (string key in new[] { "COMPOSER_REVIEW_ORIGIN", "COMPOSER_REVIEW_ORIGIN_SEQUENCE" })
            {
                Assert.Equal(changesOrigin && key.EndsWith("_SEQUENCE", StringComparison.Ordinal) == sequence ? 1 : 0,
                    Occurrences(review, Words(key)));
            }
        }

        // Paragraphs for a client-certificate endpoint, an upstream proxy and Windows authentication (HTTP/1.1), each
        // with redirects followed or not, from synthetic descriptors; the route line only for direct plans.
        [Theory]
        [InlineData("connect-to", 3)]
        [InlineData("proxy", 0)]
        [InlineData("windows-auth", 2)]
        public void TheReview_KeepsTheConfirmationsTransportAndCredentialParagraphs(string kind, int redirects)
        {
            Assert.True(ReplayConnectTo.TryParse("127.0.0.1:8443", out ReplayConnectTo endpoint));
            Assert.True(ReplayProxy.TryParse("http://proxy.xmat.test:8080", out ReplayProxy proxy));
            Assert.True(ReplayClientCertificate.TryParse(new string('A', 40), out ReplayClientCertificate certificate));
            Assert.True(ReplayCredentialOrigin.TryParse("https://xmat.test", out ReplayCredentialOrigin origin));
            ReplayTransportOptions transport = kind switch
            {
                "connect-to" => new ReplayTransportOptions(ReplayHttpVersion.Http2, endpoint, null, certificate),
                "proxy" => new ReplayTransportOptions(ReplayHttpVersion.Http11, null, proxy),
                _ => new ReplayTransportOptions(WindowsAuth: true),
            };
            var plan = new ReplayPlanPreview(
                new RequestReplayDraft { Url = "https://xmat.test/item" },
                null,
                1,
                false,
                false,
                transport,
                kind == "proxy" ? null : origin);
            var question = new PlanQuestion(
                "shown method", "shown URL", null, null, "shown endpoint", "shown origin", "shown proxy",
                "shown certificate", "shown credential origin", null, "shown body");
            var expected = new List<string>
            {
                Words("COMPOSER_REVIEW_SEND", "shown method", "shown URL"),
                Details(
                    Words(kind == "connect-to" ? "COMPOSER_HTTP_VERSION_2" : "COMPOSER_HTTP_VERSION_11"),
                    direct: kind == "windows-auth",
                    "shown body",
                    followsRedirects: redirects != 0),
            };
            switch (kind)
            {
                case "connect-to":
                    expected.Add(Words("COMPOSER_CONFIRM_CONNECT_TO", "shown endpoint", "shown origin"));
                    expected.Add(Words("COMPOSER_CONFIRM_CLIENT_CERT", "shown certificate", "shown credential origin"));
                    break;
                case "proxy":
                    expected.Add(Words("COMPOSER_CONFIRM_PROXY", "shown proxy"));
                    break;
                default:
                    expected.Add(Words("COMPOSER_CONFIRM_WINDOWS_AUTH", "shown credential origin"));
                    break;
            }

            if (redirects != 0)
            {
                expected.Add(Words("COMPOSER_CONFIRM_REDIRECTS", redirects));
            }

            expected.Add(Words("COMPOSER_REVIEW_QUESTION"));

            Assert.Equal(string.Join("\n\n", expected), RequestComposerWindow.ReviewMessage(plan, redirects, question));
        }

        // After its numbers are chosen, with the count and the first and last numbers; Yes sends each of them.
        [Fact]
        public Task ANumberedUrl_IsReviewedOnceWithItsNumbers() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(client, Answer(questions, true));
            window.ChooseSequence = () => "2-4";
            try
            {
                string url = server.Origin + "/n/#";
                Find<TextBox>(window, "UrlBox").Text = url;

                await window.ReviewBeforeSendAsync();

                Assert.Equal(
                    string.Join(
                        "\n\n",
                        Words("COMPOSER_REVIEW_SEQUENCE", 3, "GET", "2", "4", url),
                        Details(Words("COMPOSER_HTTP_VERSION_AUTO"), direct: true, Words("COMPOSER_REVIEW_BODY_NONE")),
                        Words("COMPOSER_REVIEW_QUESTION_SEQUENCE")),
                    Assert.Single(questions));
                Assert.Equal(new[] { "/n/2", "/n/3", "/n/4" }, server.Requests.Select(request => request.Target));
            }
            finally
            {
                window.Close();
            }
        });

        // Closing during the check asks nothing, even with a late plan; closing while asked sends nothing either way.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task ClosingWhileAReviewIsCheckedOrAsked_SendsNothing(bool whileAsked) => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var questions = new List<string>();
            RequestComposerWindow window = null;
            window = RequestComposerWindow.ForNewRequest(client, message =>
            {
                questions.Add(message);
                window.Close();
                return true;
            });
            var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim(whileAsked);
            window.PrepareSend = (send, _) =>
            {
                checking.TrySetResult();
                release.Wait(Patience);
                return RequestComposerWindow.CheckSend(send, client, CancellationToken.None);
            };
            try
            {
                Find<TextBox>(window, "UrlBox").Text = server.Origin + "/closed";

                Task reviewing = window.ReviewBeforeSendAsync();
                await checking.Task.WaitAsync(Patience);
                if (!whileAsked)
                {
                    window.Close();
                    release.Set();
                }

                await reviewing.WaitAsync(Patience);

                Assert.Equal(whileAsked ? 1 : 0, questions.Count);
                Assert.Equal(0, server.Connections);
                Assert.Null(window.LastResult);
            }
            finally
            {
                release.Set();
                window.Close();
            }
        });

        // How the body is made, before its length in sent bytes: text as UTF-8, Base64 decoded, a built form, held bytes as
        // loaded. Empty Base64 or held bytes stay, at 0 bytes; only empty text is no body.
        [Theory]
        [InlineData("none")]
        [InlineData("text")]
        [InlineData("base64")]
        [InlineData("empty-base64")]
        [InlineData("form")]
        [InlineData("bytes")]
        [InlineData("empty-bytes")]
        public void TheReview_CountsTheBodyAsItIsSent(string kind)
        {
            var draft = new RequestReplayDraft { Method = "POST", Url = "http://127.0.0.1:9/body" };
            string expected = Words("COMPOSER_REVIEW_BODY_NONE");
            long length = 0;
            switch (kind)
            {
                case "text":
                    draft.BodyText = "\u00e9\u20ac\U0001F600";
                    length = 9;
                    expected = Words("COMPOSER_REVIEW_BODY_TEXT", length);
                    break;
                case "base64":
                    draft.BodyText = "aGVs\r\nbG8=";
                    draft.BodyIsBase64 = true;
                    length = 5;
                    expected = Words("COMPOSER_REVIEW_BODY_BASE64", length);
                    break;
                case "empty-base64":
                    draft.BodyIsBase64 = true;
                    expected = Words("COMPOSER_REVIEW_BODY_BASE64", length);
                    break;
                case "form":
                    MultipartFormBody form = MultipartForm.Build(
                        new[]
                        {
                            MultipartPart.Text("note", "\u00e9\u20ac\U0001F600", null, CancellationToken.None),
                            MultipartPart.File("data", "data.bin", new byte[] { 0, 0xFF, 0xC3 }),
                        },
                        CancellationToken.None);
                    MultipartForm.ApplyTo(draft, form);
                    length = MultipartForm.Length(form.Parts);
                    Assert.Equal(length, form.Body.LongLength);
                    expected = Words("COMPOSER_REVIEW_BODY_FORM", length);
                    break;
                case "bytes":
                    draft.SetBodyBytes(new byte[] { 0, 0xFF, 0xC3 });
                    length = 3;
                    expected = Words("COMPOSER_REVIEW_BODY_BYTES", length);
                    break;
                case "empty-bytes":
                    draft.SetBodyBytes(Array.Empty<byte>());
                    expected = Words("COMPOSER_REVIEW_BODY_BYTES", length);
                    break;
            }

            var send = new FrozenSend(
                draft,
                kind == "form",
                0,
                ReplayHttpVersion.Auto,
                false,
                "",
                false,
                RequestComposerWindow.ComposerRouteKind.Direct,
                "",
                false,
                null);
            using var client = new RequestReplayClient();

            SendCheck found = RequestComposerWindow.CheckSend(send, client, CancellationToken.None);

            Assert.Null(found.Refusal);
            Assert.Equal(expected, found.Question.Body);
            Assert.Equal(length, found.Plan.Template.GetBodyBytes().LongLength);
        }

        // The route line only for a direct plan, and the redirect line only for one that follows none.
        private static string Details(string httpVersion, bool direct, string body, bool followsRedirects = false) =>
            string.Join(
                "\n",
                new[]
                {
                    direct ? Words("COMPOSER_REVIEW_DIRECT") : null,
                    Words("COMPOSER_REVIEW_HTTP_VERSION", httpVersion),
                    followsRedirects ? null : Words("COMPOSER_REVIEW_NO_REDIRECTS"),
                    body,
                    Words("COMPOSER_REVIEW_LIMITS", 30, 16),
                }.Where(line => line != null));

        private static int Occurrences(string text, string part)
        {
            int count = 0;
            for (int index = text.IndexOf(part, StringComparison.Ordinal);
                 index >= 0;
                 index = text.IndexOf(part, index + part.Length, StringComparison.Ordinal))
            {
                count++;
            }

            return count;
        }

        // A GET of http://127.0.0.1:PORT, captured, which Edit and resend opens with that origin as its own.
        private static ProxyConnectionModel Capture(int port, string path) =>
            new(7, "200", DateTime.UtcNow, TimeSpan.Zero, "http", $"127.0.0.1:{port}", "GET", path,
                $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n", [], "HTTP/1.1 200 OK\r\n", [], "127.0.0.1");

        private static MenuItem ReviewItem(Window window) =>
            Assert.Single(Find<ContextMenu>(window, "SendOptionsMenu").Items.OfType<MenuItem>());

        private static string ReviewShortcut =>
            new KeyGesture(Key.Enter, Shortcut).GetDisplayStringForCulture(CultureInfo.CurrentUICulture);

        private static ResourceDictionary Look(bool newLook, bool highContrast = false)
        {
            ResourceDictionary look = ThemeManager.CreateLook(newLook);
            ThemeManager.LoadTheme(look, "Light", newLook, highContrast);
            return look;
        }

        // As the focused button or the menu key opens it: ContextMenuOpening, then ContextMenuService (HostListUiTests).
        private static async Task OpenSendOptionsAsync(Button options, ContextMenu menu, bool menuKey)
        {
            Assert.True(options.Focus());
            if (menuKey)
            {
                ConstructorInfo constructor = typeof(ContextMenuEventArgs).GetConstructor(
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    binder: null,
                    new[] { typeof(object), typeof(bool), typeof(double), typeof(double) },
                    modifiers: null);
                Assert.NotNull(constructor);
                var args = (ContextMenuEventArgs)constructor.Invoke(new object[] { options, true, -1d, -1d });
                options.RaiseEvent(args);
                Assert.False(args.Handled);
                menu.PlacementTarget = options;
                menu.IsOpen = true;
            }
            else
            {
                PressAndRelease(options, Key.Space);
            }

            await WaitUntilAsync(() => menu.IsOpen && PresentationSource.FromVisual(menu) != null);
            menu.UpdateLayout();
            WpfTestHost.Pump();
        }

        private static async Task MoveToTheItemAndEscapeAsync(Button options, ContextMenu menu, MenuItem item)
        {
            Press(menu, Key.Down);
            Assert.Same(item, Keyboard.FocusedElement);
            Press(item, Key.Escape);
            await WaitUntilAsync(() => !menu.IsOpen);
            WpfTestHost.Pump();
            Assert.True(options.IsKeyboardFocused);
        }

        // The whole label, without its access key's underscore, within its row, and the shortcut once, whole or wrapped,
        // under it in the new look and beside it in the original, inside the menu. Returns the label.
        private static TextBlock AssertReadable(ContextMenu menu, MenuItem item, bool newLook)
        {
            var inside = new Rect(-0.5, -0.5, menu.ActualWidth + 1, menu.ActualHeight + 1);
            AccessText header = Assert.Single(Descendants(item).OfType<AccessText>(), text => text.IsVisible);
            Assert.Equal(Words("COMPOSER_REVIEW_BEFORE_SEND"), header.Text);
            TextBlock label = Assert.Single(Descendants(header).OfType<TextBlock>());
            double needed = Formatted(Shown(header.Text), label).WidthIncludingTrailingWhitespace;
            Assert.True(
                label.ActualWidth + 0.5 >= needed,
                $"The menu gives Review before send {label.ActualWidth:0.###} of the {needed:0.###} DIPs it needs.");
            Rect labelBounds = BoundsIn(label, menu);
            Assert.True(
                inside.Contains(labelBounds),
                $"Review before send is drawn outside the menu, at {labelBounds}.");

            TextBlock shortcut = Assert.Single(
                Descendants(item).OfType<TextBlock>(),
                text => text.IsVisible && text.Text == ReviewShortcut);
            FormattedText lines = Formatted(ReviewShortcut, shortcut);
            bool wraps = shortcut.TextWrapping != TextWrapping.NoWrap;
            if (wraps)
            {
                lines.MaxTextWidth = shortcut.ActualWidth;
            }

            double width = wraps ? lines.MinWidth : lines.WidthIncludingTrailingWhitespace;
            Assert.True(
                shortcut.ActualWidth + 0.5 >= width && shortcut.ActualHeight + 0.5 >= lines.Height,
                $"The shortcut has {shortcut.ActualWidth:0.###} x {shortcut.ActualHeight:0.###} DIPs of the " +
                $"{width:0.###} x {lines.Height:0.###} that it needs.");
            Rect shortcutBounds = BoundsIn(shortcut, menu);
            Assert.True(
                inside.Contains(shortcutBounds),
                $"The shortcut is drawn outside the menu, at {shortcutBounds}.");
            if (newLook)
            {
                Assert.Same(item.Template.FindName("Description", item), shortcut);
                Assert.True(shortcutBounds.Top + 0.5 >= labelBounds.Bottom);
            }
            else
            {
                Assert.True(shortcutBounds.Left + 0.5 >= labelBounds.Right);
            }

            return label;
        }

        private static FormattedText Formatted(string text, TextBlock shown) =>
            new(
                text,
                CultureInfo.CurrentUICulture,
                shown.FlowDirection,
                new Typeface(shown.FontFamily, shown.FontStyle, shown.FontWeight, shown.FontStretch),
                shown.FontSize,
                Brushes.Black,
                VisualTreeHelper.GetDpi(shown).PixelsPerDip);

        // As AccessText shows it: without the access key's underscore, and each doubled underscore shown once.
        private static string Shown(string text)
        {
            var shown = new StringBuilder(text.Length);
            bool marked = false;
            for (int index = 0; index < text.Length; index++)
            {
                if (text[index] == '_' && index + 1 < text.Length)
                {
                    if (text[index + 1] == '_')
                    {
                        index++;
                    }
                    else if (!marked)
                    {
                        marked = true;
                        continue;
                    }
                }

                shown.Append(text[index]);
            }

            return shown.ToString();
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

        private static Rect BoundsIn(FrameworkElement element, Visual ancestor) =>
            element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

        // As the keyboard raises it with the keys that ReadModifiers says are held: a repeat, or a press that an input
        // method or dead key took (mark). True when something took it.
        private static bool PreviewKeyDown(UIElement target, Key key, string mark = null, bool repeat = false)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            if (repeat)
            {
                Internal(args, "SetRepeat", true);
            }

            if (mark != null)
            {
                Internal(args, mark);
            }

            target.RaiseEvent(args);
            return args.Handled;
        }

        // Raises a key's KeyDown on target, as a menu or a menu item takes it.
        private static void Press(UIElement target, Key key)
        {
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
            {
                RoutedEvent = Keyboard.KeyDownEvent,
            });
            WpfTestHost.Pump();
        }

        // Each preview first, unless it was taken, as a focused button takes Space, which activates it on release.
        private static void PressAndRelease(UIElement target, Key key)
        {
            foreach ((RoutedEvent preview, RoutedEvent routed) in new[]
            {
                (Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent),
                (Keyboard.PreviewKeyUpEvent, Keyboard.KeyUpEvent),
            })
            {
                var previewArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
                {
                    RoutedEvent = preview,
                };
                target.RaiseEvent(previewArgs);
                if (!previewArgs.Handled)
                {
                    target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
                    {
                        RoutedEvent = routed,
                    });
                }
            }

            WpfTestHost.Pump();
        }

        private static void Internal(KeyEventArgs args, string name, params object[] arguments)
        {
            MethodInfo method = typeof(KeyEventArgs).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            method.Invoke(args, arguments);
        }

        private static void ShowOffscreen(Window window)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -12000;
            window.Top = -12000;
            window.ShowInTaskbar = false;
            window.Show();
            WpfTestHost.Pump();
        }

        // Shows WINDOW off screen at WIDTH x HEIGHT, also where the screen is smaller (ComposerManagedRouteTests).
        private static void ShowSized(Window window, double width, double height)
        {
            window.Width = 640;
            window.Height = 480;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -12000;
            window.Top = -12000;
            window.ShowInTaskbar = false;
            WpfTestHost.AllowSizesBeyondTheScreen(window);
            window.Width = width;
            window.Height = height;
            window.Show();
            WpfTestHost.Pump();
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(clock.Elapsed < Patience, "The condition did not hold in time.");
                await Task.Delay(10);
            }
        }

        private static Func<string, bool> Answer(List<string> questions, bool answer) => message =>
        {
            questions.Add(message);
            return answer;
        };

        private static string Words(string key, params object[] args) =>
            args.Length == 0 ? Localization.GetLocalizedString(key) : Localization.GetLocalizedString(key, args);

        private static T Find<T>(Window window, string name) where T : class =>
            Assert.IsType<T>(window.FindName(name));

        private static string Status(Window window) => Find<TextBlock>(window, "StatusText").Text;
    }
}
