// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using XMAT.Operations.Replay;

namespace XMAT.WebServiceCapture
{
    // What Resolve include tokens asks about before it reads any file: the files that the template's tokens name, each
    // once, in the order and the spelling that the template first gives them, and how many tokens there are.
    internal sealed record IncludeReview(IReadOnlyList<string> Paths, int Tokens)
    {
        // The most characters that a path shows with (UntrustedText): every character of the longest path can be an
        // escape, so a path always shows whole.
        internal const int MaxShownPathChars = IncludeTemplate.MaxPathChars * UntrustedText.MaxShownCharsPerUnit;

        // How many files it reads, such as "Read 2 files?", which its button says again.
        internal string Question => Paths.Count == 1
            ? Localization.GetLocalizedString("COMPOSER_INCLUDES_REVIEW_QUESTION_ONE")
            : Localization.GetLocalizedString("COMPOSER_INCLUDES_REVIEW_QUESTION", Paths.Count);

        internal string Action => Paths.Count == 1
            ? Localization.GetLocalizedString("COMPOSER_INCLUDES_REVIEW_ACTION_ONE")
            : Localization.GetLocalizedString("COMPOSER_INCLUDES_REVIEW_ACTION", Paths.Count);

        // What reading does, then every path whole, with each character that could hide or reorder text as \uXXXX, a
        // blank line apart, so that a long path that wraps still reads as one.
        internal string Listing =>
            Localization.GetLocalizedString("COMPOSER_INCLUDES_REVIEW_NOTE", Tokens) + "\n\n" +
                string.Join("\n\n", Paths.Select(path => UntrustedText.Show(path, MaxShownPathChars)));

        // The whole review as one text: what the composer's confirm gets.
        internal string Text => Question + "\n\n" + Listing;
    }

    // The question before Resolve include tokens reads any file, in a window of its own in both looks, since the
    // Windows message box can't scroll: the review's ConfirmPanel, whose listing scrolls in a panel of bounded size, in
    // a window no taller than the screen's work area, so Read and Cancel, under the listing, always show. Cancel has
    // the focus and is the default, so Enter declines, as Esc, Cancel and closing the window do; only Read consents.
    internal sealed class IncludeReviewWindow : Window
    {
        private readonly double _panelWidth;
        private readonly double _listingHeight;
        private bool _answered;
        private bool _fitting;
        private Rect _fitted;
        private Vector? _frame;

        internal IncludeReviewWindow(IncludeReview review)
        {
            Panel = CreatePanel(review);
            _panelWidth = Panel.Width;
            _listingHeight = Panel.SelectableMessage.MaxHeight;
            Title = Localization.GetLocalizedString("COMPOSER_INCLUDES_REVIEW_TITLE");
            Content = Panel;
            ConfirmWindow.UseDialogSettings(this);
            AutomationProperties.SetHelpText(this, review.Question);
            // Esc and Cancel are the window's own answers rather than a dialog's cancel button, so they answer the same
            // whether the window is shown modally or not.
            Panel.CancelButton.IsCancel = false;
            Panel.CancelButton.Click += (_, _) => Answer(false);
            Panel.Answered += (_, consented) => Answer(consented);
            Loaded += (_, _) => Panel.CancelButton.Focus();
            Loaded += (_, _) => FitWorkArea();
            SizeChanged += (_, _) => FitWorkArea();
            DpiChanged += (_, _) => FitWorkArea();
            LocationChanged += (_, _) => RefitOnAnotherWorkArea();
        }

        // Test seam: how Ask shows the window, by default modally, and whether Read was chosen.
        [TestSeam]
        internal static Func<IncludeReviewWindow, bool> ShowModal { get; set; }

        [TestSeam]
        internal static Func<Window, Rect> WorkAreaOf { get; set; }

        internal ConfirmPanel Panel { get; }

        // Whether Read was chosen: false until then, and when the window closes any other way.
        internal bool Consented { get; private set; }

        // The review as the window and the design system's Include review page show it: the question, then the listing,
        // as text that people can select and copy and that scrolls, and Read beside Cancel.
        internal static ConfirmPanel CreatePanel(IncludeReview review)
        {
            ArgumentNullException.ThrowIfNull(review);
            var panel = new ConfirmPanel
            {
                Heading = review.Question,
                Message = review.Listing,
                IsMessageSelectable = true,
                ConfirmText = review.Action,
            };
            AutomationProperties.SetName(
                panel.SelectableMessage, Localization.GetLocalizedString("COMPOSER_INCLUDES_REVIEW_FILES"));
            return panel;
        }

        // Whether the user chose to read the files: asked in a window centered on owner while it shows, else on the
        // screen.
        internal static bool Ask(Window owner, IncludeReview review)
        {
            var window = new IncludeReviewWindow(review);
            if (owner?.IsVisible == true)
            {
                window.Owner = owner;
            }
            else
            {
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                window.ShowInTaskbar = true;
            }

            return (ShowModal ?? ShowAndWait)(window);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (!e.Handled && e.Key == Key.Escape)
            {
                e.Handled = true;
                Answer(false);
            }
        }

        private static bool ShowAndWait(IncludeReviewWindow window)
        {
            window.ShowDialog();
            return window.Consented;
        }

        private Rect WorkArea() => (WorkAreaOf ?? ScreenWorkArea.Of)(this);

        private void FitWorkArea()
        {
            Rect work = WorkArea();
            if (_fitting || work.IsEmpty || ActualHeight <= 0)
            {
                return;
            }

            var listing = Panel.SelectableMessage;
            Vector frame = _frame ??= new Vector(ActualWidth - Panel.ActualWidth, ActualHeight - listing.ActualHeight);
            _fitting = true;
            _fitted = work;
            try
            {
                Panel.Width = Math.Clamp(work.Width - frame.X, 0, _panelWidth);
                listing.MaxHeight = Math.Clamp(work.Height - frame.Y, 0, _listingHeight);
                MaxWidth = work.Width;
                MaxHeight = work.Height;
                if (IsLoaded)
                {
                    Left = ScreenWorkArea.Within(work.Left, work.Right, Left, ActualWidth);
                    Top = ScreenWorkArea.Within(work.Top, work.Bottom, Top, ActualHeight);
                }
            }
            finally
            {
                _fitting = false;
            }
        }

        private void RefitOnAnotherWorkArea()
        {
            if (!_fitting && WorkArea() != _fitted)
            {
                FitWorkArea();
            }
        }

        private void Answer(bool consented)
        {
            if (_answered)
            {
                return;
            }

            _answered = true;
            Consented = consented;
            Close();
        }
    }
}
