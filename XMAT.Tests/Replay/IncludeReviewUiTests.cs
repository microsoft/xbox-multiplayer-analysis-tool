// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;
using static XMAT.Tests.Replay.IncludeTestSupport;

namespace XMAT.Tests.Replay
{
    // The question before Resolve include tokens reads any file, which a composer given no confirm asks in a window of
    // its own in both looks, since the Windows message box can't scroll: every path whole, in text that scrolls, in a
    // window no taller than the screen's work area, with Read and Cancel always under the text. Cancel has the focus
    // and is the default; Esc, Cancel and closing the window decline, and only Read consents. Windows show off screen,
    // unfocused, and files are read through a seam.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class IncludeReviewUiTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public IncludeReviewUiTests(CaptureUiApplicationFixture application)
        {
            _application = application;
        }

        static IncludeReviewUiTests()
        {
            Localization.LoadLanguage("en-us");
        }

        // The most that a review holds: 16 files, each path as long as a path can be and nearly all of it characters
        // that show as \uXXXX. In either look every path shows whole, in text that scrolls; the window fits the
        // screen's work area, with Read and Cancel inside it; Cancel has the focus, and Tab reaches both buttons and
        // the text, which screen readers hear by name, as they hear the window and the buttons. Esc declines, and
        // nothing is read.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task TheMostThatAReviewHolds_ShowsWhole_InEitherLook_WithItsButtonsInView(bool newLook) =>
            _application.RunAsync(async () =>
            {
                string[] paths = MostPaths();
                bool asked = false;

                (string status, List<string> reads) = await ReviewAsync(newLook, paths, dialog =>
                {
                    asked = true;
                    ConfirmPanel panel = dialog.Panel;
                    TextBox listing = panel.SelectableMessage;
                    Assert.Equal(Words("COMPOSER_INCLUDES_REVIEW_QUESTION", paths.Length), panel.Heading);
                    Assert.Equal(
                        Words("COMPOSER_INCLUDES_REVIEW_NOTE", paths.Length) + "\n\n" +
                            string.Join("\n\n", paths.Select(Shown)),
                        listing.Text);
                    Assert.All(paths, path => Assert.True(Shown(path).Length > 1500, "A path doesn't show escaped."));

                    Rect work = ScreenWorkArea.Of(dialog);
                    Assert.True(
                        dialog.ActualHeight <= work.Height + 0.5 && dialog.ActualWidth <= work.Width + 0.5,
                        $"The review is {dialog.ActualWidth}x{dialog.ActualHeight}, larger than the work area.");
                    Assert.True(listing.ExtentHeight > listing.ViewportHeight, "The listing doesn't scroll.");
                    var content = (FrameworkElement)dialog.Content;
                    var inside = new Rect(-0.5, -0.5, content.ActualWidth + 1, content.ActualHeight + 1);
                    foreach (Button button in new[] { panel.ConfirmButton, panel.CancelButton })
                    {
                        Rect bounds = button.TransformToAncestor(content).TransformBounds(new Rect(button.RenderSize));
                        Assert.True(button.IsVisible && inside.Contains(bounds), $"{Name(button)} is at {bounds}.");
                    }

                    Assert.Same(panel.CancelButton, FocusManager.GetFocusedElement(dialog));
                    Assert.True(panel.CancelButton.IsDefault && !panel.ConfirmButton.IsDefault);
                    Assert.Equal(new Control[] { panel.ConfirmButton, panel.CancelButton, listing }, TabStops(panel));
                    Assert.Equal(Words("COMPOSER_INCLUDES_REVIEW_TITLE"), Name(dialog));
                    Assert.Equal(Words("COMPOSER_INCLUDES_REVIEW_FILES"), Name(listing));
                    string read = Words("COMPOSER_INCLUDES_REVIEW_ACTION", paths.Length);
                    Assert.Equal(read.Replace("_", "", StringComparison.Ordinal), Name(panel.ConfirmButton));
                    Assert.Equal(Words("CANCEL"), Name(panel.CancelButton));
                    Assert.True(AccessKeyManager.IsKeyRegistered(PresentationSource.FromVisual(dialog), "R"));

                    Press(dialog, Key.Escape);

                    Assert.False(dialog.IsVisible);
                    return dialog.Consented;
                });

                Assert.True(asked);
                Assert.Empty(reads);
                Assert.Equal(Words("COMPOSER_INCLUDES_DECLINED"), status);
            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task OnAScreenSmallerThanTheReview_ItFitsTheWorkArea_WithTheListingAndButtonsOnIt(bool newLook) =>
            _application.RunAsync(() =>
            {
                var work = new Rect(-11800, -11900, 400, 300);
                return DeclineOnScreensAsync(newLook, _ => work, dialog => AssertFits(dialog, work));
            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task MovedOntoASmallerScreen_TheReviewFitsIt_AndAMoveOnTheSameScreenLeavesItBe(bool newLook) =>
            _application.RunAsync(() =>
            {
                var large = new Rect(-12500, -12500, 1600, 1200);
                var small = new Rect(-9000, -12000, 400, 300);
                return DeclineOnScreensAsync(newLook, window => window.Left < small.Left ? large : small, dialog =>
                {
                    Assert.True(dialog.ActualHeight > small.Height, $"The review is {dialog.ActualHeight} tall.");

                    dialog.Left = small.Left;
                    WpfTestHost.Pump();

                    AssertFits(dialog, small);
                    Rect fitted = Bounds(dialog);
                    dialog.Top = small.Top + 50;
                    WpfTestHost.Pump();

                    Assert.Equal(fitted with { Y = small.Top + 50 }, Bounds(dialog));
                });
            });

        // Only Read consents, and only then are the files read; Cancel, Esc and closing the window decline.
        [Theory]
        [InlineData("read")]
        [InlineData("cancel")]
        [InlineData("escape")]
        [InlineData("close")]
        public Task OnlyRead_Consents(string answer) => _application.RunAsync(async () =>
        {
            string[] paths = { @"C:\data\a.bin", @"C:\data\b.bin" };

            (string status, List<string> reads) = await ReviewAsync(newLook: true, paths, dialog =>
            {
                switch (answer)
                {
                    case "read":
                        dialog.Panel.ConfirmButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        break;
                    case "cancel":
                        dialog.Panel.CancelButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        break;
                    case "escape":
                        Press(dialog, Key.Escape);
                        break;
                    default:
                        dialog.Close();
                        break;
                }

                Assert.False(dialog.IsVisible);
                return dialog.Consented;
            });

            bool read = answer == "read";
            Assert.Equal(read ? paths : Array.Empty<string>(), reads);
            Assert.Equal(
                read ? Words("COMPOSER_INCLUDES_RESOLVED", 2, 2, 2L) : Words("COMPOSER_INCLUDES_DECLINED"), status);
        });

        private static async Task DeclineOnScreensAsync(
            bool newLook, Func<Window, Rect> workAreaOf, Action<IncludeReviewWindow> check)
        {
            Func<Window, Rect> previous = IncludeReviewWindow.WorkAreaOf;
            IncludeReviewWindow.WorkAreaOf = workAreaOf;
            try
            {
                (string status, List<string> reads) = await ReviewAsync(newLook, MostPaths(), dialog =>
                {
                    check(dialog);
                    Press(dialog, Key.Escape);
                    return dialog.Consented;
                });

                Assert.Empty(reads);
                Assert.Equal(Words("COMPOSER_INCLUDES_DECLINED"), status);
            }
            finally
            {
                IncludeReviewWindow.WorkAreaOf = previous;
            }
        }

        private static void AssertFits(IncludeReviewWindow dialog, Rect work)
        {
            Rect inside = Rect.Inflate(work, 0.5, 0.5);
            Rect shown = Bounds(dialog);
            Assert.True(inside.Contains(shown), $"The review is at {shown}, outside {work}.");
            ConfirmPanel panel = dialog.Panel;
            TextBox listing = panel.SelectableMessage;
            var parts = new FrameworkElement[] { listing, panel.ConfirmButton, panel.CancelButton };
            foreach (FrameworkElement part in parts)
            {
                Rect bounds = OnScreen(part);
                Assert.True(part.IsVisible && inside.Contains(bounds), $"{Name(part)} is at {bounds}.");
            }

            Assert.True(listing.ExtentHeight > listing.ViewportHeight, "The listing doesn't scroll.");
        }

        private static Rect Bounds(Window window) =>
            new(window.Left, window.Top, window.ActualWidth, window.ActualHeight);

        // Resolves the tokens of PATHS, one each, in a composer given no confirm, so that it asks in its review, which
        // ANSWER answers once it shows off screen in the look; the composer's status then, and the files it read.
        private static async Task<(string Status, List<string> Reads)> ReviewAsync(
            bool newLook, string[] paths, Func<IncludeReviewWindow, bool> answer)
        {
            bool previousLook = LookState.Current.IsNewLook;
            Func<IncludeReviewWindow, bool> previousModal = IncludeReviewWindow.ShowModal;
            var window = RequestComposerWindow.ForNewRequest();
            var reads = new List<string>();
            window.ShowQuestion = (message, _, _, _) =>
                throw new Xunit.Sdk.XunitException("A message box can't scroll: " + message);
            window.ReadIncludeFile = (path, _, _) =>
            {
                lock (reads)
                {
                    reads.Add(path);
                }

                return Task.FromResult(new ReplayBodyRead(new byte[] { 1 }, null));
            };
            try
            {
                LookState.Current.IsNewLook = newLook;
                IncludeReviewWindow.ShowModal = dialog =>
                {
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    dialog.Resources.MergedDictionaries.Add(look);
                    dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                    dialog.Left = -12000;
                    dialog.Top = -12000;
                    dialog.ShowActivated = false;
                    dialog.Show();
                    WpfTestHost.Pump();
                    try
                    {
                        return answer(dialog);
                    }
                    finally
                    {
                        if (dialog.IsVisible)
                        {
                            dialog.Close();
                        }
                    }
                };
                ((TextBox)window.FindName("BodyBox")).Text = string.Concat(paths.Select(path => Token(path)));

                await window.ResolveIncludesAsync();

                return (((TextBlock)window.FindName("StatusText")).Text, reads);
            }
            finally
            {
                IncludeReviewWindow.ShowModal = previousModal;
                LookState.Current.IsNewLook = previousLook;
                window.Close();
            }
        }

        // Sixteen paths as long as a path can be, 260 characters: a folder of 236 and a file of 20, every character of
        // their names one that shows as \uXXXX, each path's file in a format character of its own.
        private static string[] MostPaths()
        {
            const string Hidden =
                "\u200b\u200c\u200d\u200e\u200f\u202a\u202b\u202c\u202d\u202e\u2060\u2061\u2062\u2063\u2064\ufeff";
            string folder = @"C:\" + new string('\u2060', 236);
            return Enumerable.Range(0, IncludeTemplate.MaxFiles)
                .Select(index => folder + @"\" + new string(Hidden[index], 20)).ToArray();
        }

        // The controls that Tab stops at under ROOT, in the order that it takes them: the logical tree's.
        private static List<Control> TabStops(DependencyObject root)
        {
            var stops = new List<Control>();
            foreach (DependencyObject child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is Control { IsVisible: true, Focusable: true, IsTabStop: true } control)
                {
                    stops.Add(control);
                }

                stops.AddRange(TabStops(child));
            }

            return stops;
        }

        private static void Press(Window window, Key key) =>
            window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            });

        private static string Name(UIElement element) =>
            UIElementAutomationPeer.CreatePeerForElement(element).GetName();

        private static Rect OnScreen(FrameworkElement element)
        {
            Matrix fromDevice = PresentationSource.FromVisual(element).CompositionTarget.TransformFromDevice;
            return new Rect(
                fromDevice.Transform(element.PointToScreen(new Point())),
                fromDevice.Transform(element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight))));
        }

        // A path as the review shows it: whole, with each character that could hide or reorder text as \uXXXX.
        private static string Shown(string path) => UntrustedText.Show(path, IncludeTemplate.MaxPathChars * 6);

        private static string Words(string key, params object[] args) =>
            args.Length == 0 ? Localization.GetLocalizedString(key) : Localization.GetLocalizedString(key, args);
    }
}
