// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using XMAT.Tests.Proxy;

namespace XMAT.Tests
{
    // The shared message helper (DIALOG-2): in the new look, MessageWindow shows a message with MessageBox's buttons,
    // answers, keys and screen reader names, each button labeled with what its answer does; the original look, and a
    // message that the new look can't show, keep the Windows message box with the same parameters. A caller on another
    // thread is answered on the UI thread, or by the Windows message box on its own thread while the UI thread waits for
    // it. The thread tests hold the UI thread, so the class runs alone.
    [Collection(IsolatedProxyTests.Name)]
    public class MessageWindowTests
    {
        public static TheoryData<MessageBoxButton, MessageBoxResult, string, string, bool, string[], MessageBoxResult[], MessageBoxResult, MessageBoxResult> ButtonSets =>
            new()
            {
                // A notice's one button says Close, and Esc and closing the window answer OK.
                { MessageBoxButton.OK, MessageBoxResult.None, null, null, false, new[] { "Close" },
                    new[] { MessageBoxResult.OK }, MessageBoxResult.OK, MessageBoxResult.OK },
                // Without a default, the first button is the default, as in MessageBox.
                { MessageBoxButton.OKCancel, MessageBoxResult.None, "Export rows", null, false, new[] { "Export rows", "Cancel" },
                    new[] { MessageBoxResult.OK, MessageBoxResult.Cancel }, MessageBoxResult.OK, MessageBoxResult.Cancel },
                { MessageBoxButton.OKCancel, MessageBoxResult.Cancel, "Export report", null, false, new[] { "Export report", "Cancel" },
                    new[] { MessageBoxResult.OK, MessageBoxResult.Cancel }, MessageBoxResult.Cancel, MessageBoxResult.Cancel },
                // A question's No says Cancel unless the labels say otherwise, and then Esc and closing the window answer No,
                // as Cancel does (DIALOG-1).
                { MessageBoxButton.YesNo, MessageBoxResult.No, "Restart as administrator", null, false,
                    new[] { "Restart as administrator", "Cancel" }, new[] { MessageBoxResult.Yes, MessageBoxResult.No },
                    MessageBoxResult.No, MessageBoxResult.No },
                // A decline of its own is a choice, so the question must be answered, as in Windows: Esc does nothing.
                { MessageBoxButton.YesNo, MessageBoxResult.None, "Turn off proxy", "Leave it on", false,
                    new[] { "Turn off proxy", "Leave it on" }, new[] { MessageBoxResult.Yes, MessageBoxResult.No },
                    MessageBoxResult.Yes, MessageBoxResult.None },
                { MessageBoxButton.YesNoCancel, MessageBoxResult.None, "Save", "Don't save", false,
                    new[] { "Save", "Don't save", "Cancel" },
                    new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
                    MessageBoxResult.Yes, MessageBoxResult.Cancel },
                // Without labels, a question keeps the Windows message box's words, and its Yes or No must be chosen.
                { MessageBoxButton.YesNo, MessageBoxResult.None, null, null, false, new[] { "Yes", "No" },
                    new[] { MessageBoxResult.Yes, MessageBoxResult.No }, MessageBoxResult.Yes, MessageBoxResult.None },
                // DIALOG-1: a question about an action that can't be undone defaults to the answer that changes nothing.
                { MessageBoxButton.OKCancel, MessageBoxResult.OK, "Disable proxy", null, true, new[] { "Disable proxy", "Cancel" },
                    new[] { MessageBoxResult.OK, MessageBoxResult.Cancel }, MessageBoxResult.Cancel, MessageBoxResult.Cancel },
                { MessageBoxButton.YesNo, MessageBoxResult.Yes, "Replace script", null, true, new[] { "Replace script", "Cancel" },
                    new[] { MessageBoxResult.Yes, MessageBoxResult.No }, MessageBoxResult.No, MessageBoxResult.No },
            };

        // Each button set's labels and answers, in MessageBox's order, its default answer, which has the focus, and what
        // Esc and closing the window answer. A question that must be answered has no Close in its title bar and stays
        // open until one of its answers is chosen.
        [Theory]
        [MemberData(nameof(ButtonSets))]
        public void NewLook_LabelsEachButtonSet_WithItsDefaultAndEscapeAnswers(
            MessageBoxButton button, MessageBoxResult defaultResult, string action, string decline, bool destructive,
            string[] expectedLabels, MessageBoxResult[] expectedResults, MessageBoxResult expectedDefault,
            MessageBoxResult expectedEscape)
        {
            MessageLabels labels = action == null ? null : new MessageLabels(action, decline, destructive);
            foreach (bool escape in new[] { true, false })
            {
                WpfTestHost.Run(_ =>
                {
                    MessageWindow window = ShowOffScreen(
                        new MessageWindow("Text", "Caption", button, MessageBoxImage.Warning, defaultResult, labels));
                    try
                    {
                        Assert.Equal(expectedLabels, window.Choices.Select(choice => choice.Label));
                        Assert.Equal(window.Choices.Select(choice => choice.Button), window.Panel.ShownButtons);
                        Assert.Equal(expectedResults, window.Choices.Select(choice => choice.Result));
                        Assert.Equal(expectedDefault, window.Choices.Single(choice => choice.Button.IsDefault).Result);
                        Assert.Same(window.DefaultButton, FocusManager.GetFocusedElement(window));
                        Assert.All(window.Choices, choice => Assert.False(choice.Button.IsCancel));
                        Assert.Equal(expectedEscape, window.EscapeResult);
                        Assert.Equal(expectedEscape != MessageBoxResult.None, IsCloseEnabled(window));
                        Assert.Equal(destructive,
                            ReferenceEquals(window.Panel.ConfirmButton.Style, window.TryFindResource("DangerButtonStyle")));

                        if (escape)
                        {
                            window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape)
                            {
                                RoutedEvent = Keyboard.PreviewKeyDownEvent,
                            });
                        }
                        else
                        {
                            window.Close();
                        }

                        WpfTestHost.Pump();
                        Assert.Equal(expectedEscape != MessageBoxResult.None, !window.IsVisible);
                        Assert.Equal(expectedEscape, window.Result);
                        if (window.IsVisible)
                        {
                            Click(window.Choices[^1].Button);
                            Assert.False(window.IsVisible);
                            Assert.Equal(expectedResults[^1], window.Result);
                        }
                    }
                    finally
                    {
                        CloseAnswering(window);
                    }
                });
            }
        }

        public static TheoryData<MessageBoxButton, string, string, string[], string[], MessageBoxResult[]> AccessKeys =>
            new()
            {
                // The Windows message box's Yes and No, which Y and N answer.
                { MessageBoxButton.YesNo, null, null, new[] { "Yes", "No" }, new[] { "Y", "N" },
                    new[] { MessageBoxResult.Yes, MessageBoxResult.No } },
                // Each button takes the first letter of its label that no button before it took.
                { MessageBoxButton.YesNoCancel, "Save", "Don't save", new[] { "Save", "Don't save", "Cancel" },
                    new[] { "S", "D", "C" }, new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel } },
                { MessageBoxButton.OKCancel, "Change configuration", null, new[] { "Change configuration", "Cancel" },
                    new[] { "C", "A" }, new[] { MessageBoxResult.OK, MessageBoxResult.Cancel } },
                // A label's own underscore shows as it is.
                { MessageBoxButton.OK, "Open my_capture.xmat", null, new[] { "Open my_capture.xmat" }, new[] { "O" },
                    new[] { MessageBoxResult.OK } },
            };

        // Each button has an access key, as the Windows message box's &Yes and &No, and its letter answers without Alt, as
        // there, while focus is on a button or in the read-only text, which leaves the letter to the access keys.
        [Theory]
        [MemberData(nameof(AccessKeys))]
        public void NewLook_EachButtonsAccessKey_AnswersWithoutAlt(
            MessageBoxButton button, string action, string decline, string[] texts, string[] keys, MessageBoxResult[] results)
        {
            MessageLabels labels = action == null ? null : new MessageLabels(action, decline);
            for (int index = 0; index < keys.Length; index++)
            {
                foreach (bool inText in new[] { false, true })
                {
                    WpfTestHost.Run(_ =>
                    {
                        var window = new MessageWindow("Text", "Caption", button, MessageBoxImage.Question, labels: labels);
                        PlaceOffScreen(window);
                        window.Show();
                        WpfTestHost.Pump();
                        try
                        {
                            AutomationPeer[] shown = window.Choices
                                .Select(choice => UIElementAutomationPeer.CreatePeerForElement(choice.Button)).ToArray();
                            Assert.Equal(texts, shown.Select(peer => peer.GetName()));
                            Assert.Equal(keys, window.Choices.Select(choice =>
                                char.ToUpperInvariant(Descendant<AccessText>(choice.Button).AccessKey).ToString()));

                            TypeText(inText ? window.Panel.SelectableMessage : window.DefaultButton, keys[index].ToLowerInvariant());
                            Assert.False(window.IsVisible);
                            Assert.Equal(results[index], window.Result);
                        }
                        finally
                        {
                            CloseAnswering(window);
                        }
                    });
                }
            }
        }

        // The window's name is its caption and its help text the message, so screen readers announce both, and it is a
        // dialog; the message is read-only text, labeled by the caption. Ctrl+C copies the message as the Windows message
        // box does. Each severity has its icon from Styles/Status.xaml.
        [Fact]
        public void NewLook_NamesTheMessageForScreenReaders_CopiesIt_AndShowsItsSeverity()
        {
            WpfTestHost.Run(_ =>
            {
                MessageWindow window = ShowOffScreen(new MessageWindow("The capture file could not be saved.",
                    "Unable to Save Capture", MessageBoxButton.YesNo, MessageBoxImage.Error,
                    labels: new MessageLabels("Retry", "Leave it")));
                try
                {
                    Assert.Equal("Unable to Save Capture", window.Title);
                    Assert.Equal("Unable to Save Capture", AutomationProperties.GetName(window));
                    Assert.Equal("The capture file could not be saved.", AutomationProperties.GetHelpText(window));
                    Assert.True(AutomationProperties.GetIsDialog(window));
                    Assert.Same(window.Panel.HeadingText, AutomationProperties.GetLabeledBy(window.Panel.SelectableMessage));
                    Assert.True(window.Panel.SelectableMessage.IsVisible && window.Panel.SelectableMessage.IsReadOnly);
                    Assert.False(window.Panel.MessageText.IsVisible);
                    Assert.False(window.Panel.TechnicalDisclosure.IsVisible);
                    Assert.Equal("The capture file could not be saved.", window.Panel.SelectableMessage.Text);

                    string copied = null;
                    window.CopyText = text => copied = text;
                    window.CopyMessage();
                    const string Rule = "---------------------------";
                    Assert.Equal(
                        string.Join(Environment.NewLine, Rule, "Unable to Save Capture", Rule,
                            "The capture file could not be saved.", Rule, "Retry   Leave it   ", Rule, string.Empty),
                        copied);
                }
                finally
                {
                    CloseAnswering(window);
                }

                foreach ((MessageBoxImage icon, string geometry) in new[]
                {
                    (MessageBoxImage.Error, "ProblemIconGeometry"),
                    (MessageBoxImage.Warning, "AttentionIconGeometry"),
                    (MessageBoxImage.Information, "InformationIconGeometry"),
                    (MessageBoxImage.Question, "QuestionIconGeometry"),
                    (MessageBoxImage.None, null),
                })
                {
                    var panel = new ConfirmPanel();
                    panel.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/XboxMultiplayerAnalysisTool;component/Styles/Status.xaml"),
                    });
                    panel.Severity = icon;
                    Assert.Equal(geometry != null, panel.SeverityIcon.Visibility == Visibility.Visible);
                    Assert.Same(geometry == null ? null : panel.TryFindResource(geometry), panel.SeverityIcon.Data);
                }
            });
        }

        // With the new look off, a message is the Windows message box, with the parameters the caller gave, and returns its
        // answer; the new look's labels change nothing.
        [Fact]
        public void OriginalLook_ShowsTheWindowsMessageBox_WithTheSameParameters()
        {
            var calls = new List<(Window Owner, string Text, string Caption, MessageBoxButton Button, MessageBoxImage Icon, MessageBoxResult Default)>();
            WpfTestHost.Run(owner =>
            {
                bool wasNewLook = LookState.Current.IsNewLook;
                LookState.Current.IsNewLook = false;
                MessageWindow.ShowInWindows = (window, text, caption, button, icon, defaultResult) =>
                {
                    calls.Add((window, text, caption, button, icon, defaultResult));
                    return MessageBoxResult.No;
                };
                MessageWindow.ShowModal = _ => throw new InvalidOperationException("The original look showed the new look's window.");
                try
                {
                    Assert.Equal(MessageBoxResult.No, MessageWindow.Show(owner, "Replace it?", "Replace Script",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No,
                        new MessageLabels("Replace script", IsDestructive: true)));
                    Assert.Equal(MessageBoxResult.No, MessageWindow.Show("A proxy operation is still running."));
                }
                finally
                {
                    MessageWindow.ShowInWindows = null;
                    MessageWindow.ShowModal = null;
                    LookState.Current.IsNewLook = wasNewLook;
                }

                Assert.Equal(
                    new[]
                    {
                        (owner, "Replace it?", "Replace Script", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No),
                        ((Window)null, "A proxy operation is still running.", string.Empty, MessageBoxButton.OK,
                            MessageBoxImage.None, MessageBoxResult.None),
                    },
                    calls);
            });
        }

        // Technical text, such as an exception's, shows under Details, closed until it is opened: read only, in the code
        // font, without wrapping, scrolling both ways. The message is the summary, and Ctrl+C copies the details after it.
        [Fact]
        public void NewLook_ShowsTechnicalDetailsClosedUnderDetails_AndCopiesThem()
        {
            const string Trace = "System.InvalidOperationException: The window can't show.\r\n" +
                "   at XMAT.MainWindow.Window_Loaded(Object sender, RoutedEventArgs e)";
            const string Summary = "An unexpected error occurred, and XMAT will close.";
            WpfTestHost.Run(_ =>
            {
                MessageWindow window = ShowOffScreen(new MessageWindow("Unhandled exception, logs placed on desktop: " + Trace,
                    "Unhandled Exception!", MessageBoxButton.OK, MessageBoxImage.Error,
                    details: new MessageDetails(Trace, Summary)));
                try
                {
                    ConfirmPanel panel = window.Panel;
                    Assert.Equal(Summary, panel.SelectableMessage.Text);
                    Assert.Equal(Summary, AutomationProperties.GetHelpText(window));
                    Assert.True(panel.TechnicalDisclosure.IsVisible);
                    Assert.False(panel.TechnicalDisclosure.IsExpanded);
                    Assert.False(panel.TechnicalText.IsVisible);
                    var toggle = Assert.IsType<ToggleButton>(
                        panel.TechnicalDisclosure.Template.FindName("HeaderSite", panel.TechnicalDisclosure));
                    Assert.Equal("Details", toggle.Content);
                    Assert.Equal(Trace, panel.TechnicalText.Text);
                    Assert.True(panel.TechnicalText.IsReadOnly);
                    Assert.Equal(TextWrapping.NoWrap, panel.TechnicalText.TextWrapping);
                    Assert.Equal(ScrollBarVisibility.Auto, panel.TechnicalText.HorizontalScrollBarVisibility);
                    Assert.Equal(ScrollBarVisibility.Auto, panel.TechnicalText.VerticalScrollBarVisibility);
                    Assert.Same(window.TryFindResource("CodeFontFamily"), panel.TechnicalText.FontFamily);

                    toggle.IsChecked = true;
                    WpfTestHost.Pump();
                    Assert.True(panel.TechnicalText.IsVisible);

                    string copied = null;
                    window.CopyText = text => copied = text;
                    window.CopyMessage();
                    const string Rule = "---------------------------";
                    Assert.Equal(
                        string.Join(Environment.NewLine, Rule, "Unhandled Exception!", Rule, Summary, string.Empty, Trace,
                            Rule, "Close   ", Rule, string.Empty),
                        copied);
                }
                finally
                {
                    CloseAnswering(window);
                }
            });
        }

        // The Windows message box shows a message with technical details as it always has: the caller's whole text, which
        // combines the message and the details, in the original look and when the new look's window fails.
        [Fact]
        public void TheWindowsMessageBox_ShowsTheWholeText_OfAMessageWithDetails()
        {
            const string Trace = "System.InvalidOperationException: The window can't show.";
            const string Text = "Unhandled exception, logs placed on desktop: " + Trace;
            var details = new MessageDetails(Trace, "An unexpected error occurred, and XMAT will close.");
            var shown = new List<string>();
            MessageWindow.ShowInWindows = (_, text, _, _, _, _) =>
            {
                shown.Add(text);
                return MessageBoxResult.OK;
            };
            MessageWindow.ShowModal = _ => throw new InvalidOperationException("The window can't show.");
            try
            {
                WpfTestHost.Run(_ =>
                {
                    bool wasNewLook = LookState.Current.IsNewLook;
                    LookState.Current.IsNewLook = false;
                    try
                    {
                        MessageWindow.Show(Text, "Unhandled Exception!", MessageBoxButton.OK, MessageBoxImage.Error, details: details);
                    }
                    finally
                    {
                        LookState.Current.IsNewLook = wasNewLook;
                    }
                });
                WithNewLookResources(() => WpfTestHost.Run(_ =>
                    MessageWindow.Show(Text, "Unhandled Exception!", MessageBoxButton.OK, MessageBoxImage.Error, details: details)));
            }
            finally
            {
                MessageWindow.ShowInWindows = null;
                MessageWindow.ShowModal = null;
            }

            Assert.Equal(new[] { Text, Text }, shown);
        }

        // In the new look, the message shows in its window, centered on the caller's window, with the labels. When that
        // window fails, the Windows message box shows the message instead.
        [Fact]
        public void NewLook_ShowsItsWindowCenteredOnTheOwner_OrTheWindowsMessageBoxWhenTheWindowFails()
        {
            WithNewLookResources(() => WpfTestHost.Run(owner =>
            {
                WpfTestHost.Show(owner, new Grid());
                MessageWindow shown = null;
                var windowsMessageBoxes = new List<Window>();
                MessageWindow.ShowModal = window =>
                {
                    shown = window;
                    return Answer(window, 0);
                };
                MessageWindow.ShowInWindows = (messageOwner, _, _, _, _, _) =>
                {
                    windowsMessageBoxes.Add(messageOwner);
                    return MessageBoxResult.Cancel;
                };
                try
                {
                    Assert.Equal(MessageBoxResult.OK, MessageWindow.Show(owner, "Export the report?", "Export",
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning, labels: new MessageLabels("Export report")));
                    Assert.Same(owner, shown.Owner);
                    Assert.Equal(WindowStartupLocation.CenterOwner, shown.WindowStartupLocation);
                    Assert.Equal("Export report", shown.Choices[0].Label);
                    Assert.Empty(windowsMessageBoxes);

                    MessageWindow failed = null;
                    MessageWindow.ShowModal = window =>
                    {
                        failed = window;
                        throw new InvalidOperationException("The window can't show.");
                    };
                    Assert.Equal(MessageBoxResult.Cancel, MessageWindow.Show(owner, "Export the report?", "Export",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, labels: new MessageLabels("Export report")));
                    Assert.Equal(new[] { owner }, windowsMessageBoxes);
                    Assert.DoesNotContain(failed, Application.Current.Windows.OfType<Window>());
                }
                finally
                {
                    MessageWindow.ShowModal = null;
                    MessageWindow.ShowInWindows = null;
                }
            }));
        }

        // Once the window is on screen, an exception from other code that its dialog's loop runs, such as a callback queued
        // meanwhile, isn't the message's: the window closes and the exception goes on, as it would have without the
        // message, and the Windows message box doesn't show the message again.
        [Fact]
        public void NewLook_ACallbackThatFailsOnceTheWindowShows_ClosesItAndGoesOn()
        {
            WithNewLookResources(() => WpfTestHost.Run(owner =>
            {
                WpfTestHost.Show(owner, new Grid());
                var failure = new InvalidOperationException("A callback failed.");
                MessageWindow shown = null;
                int windowsMessageBoxes = 0;
                MessageWindow.ShowInWindows = (_, _, _, _, _, _) =>
                {
                    windowsMessageBoxes++;
                    return MessageBoxResult.OK;
                };
                MessageWindow.ShowModal = window =>
                {
                    shown = window;
                    PlaceOffScreen(window);
                    window.ContentRendered += (_, _) => window.Dispatcher.BeginInvoke(new Action(() => throw failure));
                    // A window that never renders is answered, so the test fails rather than waits.
                    var guard = new DispatcherTimer(
                        TimeSpan.FromSeconds(30), DispatcherPriority.Normal, (_, _) => CloseAnswering(window), window.Dispatcher);
                    try
                    {
                        window.ShowDialog();
                    }
                    finally
                    {
                        guard.Stop();
                    }

                    return window.Result;
                };
                try
                {
                    Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => MessageWindow.Show(owner,
                        "The analysis report was exported.", "Analysis Report Exported", MessageBoxButton.OK,
                        MessageBoxImage.Information)));
                    Assert.True(shown.HasRendered);
                    Assert.False(shown.IsVisible);
                    Assert.DoesNotContain(shown, Application.Current.Windows.OfType<Window>());
                    Assert.Equal(0, windowsMessageBoxes);
                }
                finally
                {
                    MessageWindow.ShowModal = null;
                    MessageWindow.ShowInWindows = null;
                }
            }));
        }

        // A window that fails while it opens, before it is on screen, closes, and the Windows message box shows the message
        // instead. The dialog's loop may have run other code by then, so the exception goes on after the message.
        [Fact]
        public void NewLook_AWindowThatFailsWhileItOpens_ShowsTheWindowsMessageBox_ThenTheExceptionGoesOn()
        {
            WithNewLookResources(() => WpfTestHost.Run(owner =>
            {
                WpfTestHost.Show(owner, new Grid());
                var failure = new InvalidOperationException("The window failed while it opened.");
                MessageWindow opened = null;
                var windowsMessageBoxes = new List<string>();
                MessageWindow.ShowInWindows = (_, text, _, _, _, _) =>
                {
                    windowsMessageBoxes.Add(text);
                    return MessageBoxResult.OK;
                };
                MessageWindow.ShowModal = window =>
                {
                    opened = window;
                    PlaceOffScreen(window);
                    window.Show();
                    throw failure;
                };
                try
                {
                    Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => MessageWindow.Show(owner,
                        "The analysis report was exported.", "Analysis Report Exported", MessageBoxButton.OK,
                        MessageBoxImage.Information)));
                    Assert.False(opened.HasRendered);
                    Assert.False(opened.IsVisible);
                    Assert.Equal(new[] { "The analysis report was exported." }, windowsMessageBoxes);
                }
                finally
                {
                    MessageWindow.ShowModal = null;
                    MessageWindow.ShowInWindows = null;
                }
            }));
        }

        // A caller on another thread gets its answer from the new look's window, which shows on the UI thread.
        [Fact]
        public void NewLook_FromAnotherThread_ShowsOnTheUiThread()
        {
            WithNewLookResources(() =>
            {
                bool onUiThread = false;
                string label = null;
                MessageWindow.ShowModal = window =>
                {
                    onUiThread = window.CheckAccess() && Application.Current.Dispatcher.CheckAccess();
                    label = window.Choices[0].Label;
                    return Answer(window, 0);
                };
                MessageWindow.ShowInWindows = (_, _, _, _, _, _) =>
                    throw new InvalidOperationException("The message fell back to the Windows message box.");
                try
                {
                    MessageBoxResult result = MessageBoxResult.None;
                    var caller = new Thread(() => result = MessageWindow.Show("Turn this proxy off now?",
                        "Windows Proxy Settings", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                        labels: new MessageLabels("Turn off proxy", "Leave it on")))
                    {
                        IsBackground = true,
                    };
                    caller.Start();
                    Assert.True(caller.Join(TimeSpan.FromSeconds(30)), "The caller wasn't answered.");
                    Assert.Equal(MessageBoxResult.Yes, result);
                    Assert.True(onUiThread, "The message didn't show on the UI thread.");
                    Assert.Equal("Turn off proxy", label);
                }
                finally
                {
                    MessageWindow.ShowModal = null;
                    MessageWindow.ShowInWindows = null;
                }
            });
        }

        // A caller on another thread that the UI thread is waiting for gets the Windows message box on its own thread
        // rather than a deadlock, and the new look's window doesn't show later.
        [Fact]
        public void NewLook_FromAnotherThread_WhileTheUiThreadWaitsForIt_ShowsTheWindowsMessageBox()
        {
            WithNewLookResources(() =>
            {
                int newLookWindows = 0;
                Thread fellBackOn = null;
                bool fellBackWithOwner = true;
                TimeSpan timeout = MessageWindow.UiStartTimeout;
                MessageWindow.UiStartTimeout = TimeSpan.FromMilliseconds(200);
                MessageWindow.ShowModal = window =>
                {
                    newLookWindows++;
                    return Answer(window, 0);
                };
                MessageWindow.ShowInWindows = (owner, _, _, _, _, _) =>
                {
                    fellBackOn = Thread.CurrentThread;
                    fellBackWithOwner = owner != null;
                    return MessageBoxResult.No;
                };
                try
                {
                    MessageBoxResult result = MessageBoxResult.None;
                    Thread caller = null;
                    WpfTestHost.Run(owner =>
                    {
                        WpfTestHost.Show(owner, new Grid());
                        caller = new Thread(() => result = MessageWindow.Show(owner, "Disable the Xbox proxy now?",
                            "Xbox Proxy May Still Be Enabled", MessageBoxButton.YesNo, MessageBoxImage.Warning))
                        {
                            IsBackground = true,
                        };
                        caller.Start();
                        // The UI thread waits for the caller, as a blocking wait on a background task does.
                        Assert.True(caller.Join(TimeSpan.FromSeconds(30)), "The caller and the UI thread deadlocked.");
                        WpfTestHost.Pump();
                    });

                    Assert.Equal(MessageBoxResult.No, result);
                    Assert.Same(caller, fellBackOn);
                    Assert.False(fellBackWithOwner, "The Windows message box on the caller's thread took the UI thread's window.");
                    Assert.Equal(0, newLookWindows);
                }
                finally
                {
                    MessageWindow.UiStartTimeout = timeout;
                    MessageWindow.ShowModal = null;
                    MessageWindow.ShowInWindows = null;
                }
            });
        }

        // An exception that ends XMAT shows its message in the new look on the UI thread, with the exception under Details.
        // On another thread, it shows on that thread, in the Windows message box with its whole text, without waiting for
        // the UI thread, which may be waiting for a lock that the crashing thread still holds.
        [Fact]
        public void AnUnhandledException_ShowsInTheNewLookOnTheUiThread_AndOnItsOwnThreadElsewhere()
        {
            var failure = new InvalidOperationException("A worker failed.");
            string text = Localization.GetLocalizedString("UNHANDLED_EXCEPTION_HANDLER_MESSAGE", failure);
            WithNewLookResources(() =>
            {
                TimeSpan timeout = MessageWindow.UiStartTimeout;
                MessageWindow newLook = null;
                var windowsMessageBoxes = new List<(Thread Thread, Window Owner, string Text)>();
                MessageWindow.ShowModal = window =>
                {
                    newLook = window;
                    return Answer(window, 0);
                };
                MessageWindow.ShowInWindows = (owner, shown, _, _, _, _) =>
                {
                    windowsMessageBoxes.Add((Thread.CurrentThread, owner, shown));
                    return MessageBoxResult.OK;
                };
                try
                {
                    WpfTestHost.Run(_ => App.ShowUnhandledExceptionMessage(failure));
                    Assert.Equal(failure.ToString(), newLook.Details);
                    Assert.Empty(windowsMessageBoxes);

                    // The UI thread would start the message only after it stops waiting for the crashing thread.
                    MessageWindow.UiStartTimeout = TimeSpan.FromMinutes(10);
                    newLook = null;
                    Thread crashing = null;
                    WpfTestHost.Run(_ =>
                    {
                        crashing = new Thread(() => App.ShowUnhandledExceptionMessage(failure)) { IsBackground = true };
                        crashing.Start();
                        Assert.True(crashing.Join(TimeSpan.FromSeconds(30)), "The crash's message waited for the UI thread.");
                    });
                    Assert.Null(newLook);
                    Assert.Equal(new[] { (crashing, (Window)null, text) }, windowsMessageBoxes);
                }
                finally
                {
                    MessageWindow.UiStartTimeout = timeout;
                    MessageWindow.ShowModal = null;
                    MessageWindow.ShowInWindows = null;
                }
            });
        }

        // Runs TEST with the new look chosen and the resources its window needs in the application's: the test
        // application holds the light theme and the new look's styles, and the spacing tokens are added for the test.
        private static void WithNewLookResources(Action test)
        {
            var spacing = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/XboxMultiplayerAnalysisTool;component/Styles/Spacing.xaml"),
            };
            bool wasNewLook = true;
            WpfTestHost.Run(_ =>
            {
                wasNewLook = LookState.Current.IsNewLook;
                LookState.Current.IsNewLook = true;
                Application.Current.Resources.MergedDictionaries.Add(spacing);
            });
            try
            {
                test();
            }
            finally
            {
                WpfTestHost.Run(_ =>
                {
                    Application.Current.Resources.MergedDictionaries.Remove(spacing);
                    LookState.Current.IsNewLook = wasNewLook;
                });
            }
        }

        // Shows WINDOW off screen in the new look's light theme, as XMAT shows it, without taking the focus.
        private static MessageWindow ShowOffScreen(MessageWindow window)
        {
            ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
            ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
            window.Resources.MergedDictionaries.Add(look);
            PlaceOffScreen(window);
            window.Show();
            WpfTestHost.Pump();
            return window;
        }

        // Places WINDOW off screen, where it shows without taking the focus.
        private static void PlaceOffScreen(Window window)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -12000;
            window.Top = -12000;
            window.ShowActivated = false;
        }

        // Types TEXT into SOURCE as the keyboard does without Alt: through the input manager, where the access keys get
        // the text that SOURCE leaves.
        private static void TypeText(IInputElement source, string text)
        {
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, source, text));
            WpfTestHost.Pump();
        }

        // The first T in ROOT's visual tree, or null.
        private static T Descendant<T>(DependencyObject root) where T : DependencyObject
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                if ((child as T ?? Descendant<T>(child)) is T found)
                {
                    return found;
                }
            }

            return null;
        }

        // Chooses WINDOW's answer at INDEX, as a click does, and returns it.
        private static MessageBoxResult Answer(MessageWindow window, int index)
        {
            Click(window.Choices[index].Button);
            return window.Result;
        }

        private static void Click(ButtonBase button)
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            WpfTestHost.Pump();
        }

        // Closes WINDOW, choosing its last answer first if it has none, as a question that must be answered needs.
        private static void CloseAnswering(MessageWindow window)
        {
            if (!window.IsAnswered)
            {
                Click(window.Choices[^1].Button);
            }

            if (window.IsVisible)
            {
                window.Close();
            }
        }

        // Whether WINDOW's title bar offers Close: the Close of its system menu isn't grayed.
        private static bool IsCloseEnabled(Window window)
        {
            IntPtr menu = NativeMethods.GetSystemMenu(new WindowInteropHelper(window).Handle, false);
            return (NativeMethods.GetMenuState(menu, NativeMethods.CloseCommand, NativeMethods.ByCommand) &
                NativeMethods.Grayed) == 0;
        }

        private static class NativeMethods
        {
            internal const uint CloseCommand = 0xF060;
            internal const uint ByCommand = 0x0;
            internal const uint Grayed = 0x1;

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern IntPtr GetSystemMenu(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool revert);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern uint GetMenuState(IntPtr menu, uint item, uint flags);
        }
    }
}
