// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace XMAT
{
    // A confirmation's content: Heading asks the question, such as "Delete 12 sessions?", Message says what the action
    // does, Details lists the counts that matter, and ConfirmText labels the action's button, such as "Delete 12
    // sessions". IsDestructive makes that button red, for an action that can't be undone. Cancel is the default answer,
    // so Enter and Esc both cancel. Answered says which button was chosen.
    //
    // MessageWindow lays out a message with it as well: Severity puts an icon before the heading, IsMessageSelectable
    // lets people select and copy the message, TechnicalDetails puts technical text, such as an exception's, under
    // Details, DeclineText adds a button between the action's and Cancel, such as "Don't save", and CanCancel takes
    // Cancel away from a notice or a question that only Yes or No answers.
    public partial class ConfirmPanel : UserControl
    {
        private bool _isDestructive;
        private MessageBoxImage _severity;

        public ConfirmPanel()
        {
            InitializeComponent();
            CancelButton.Content = Localization.GetLocalizedString("CANCEL");
        }

        // Raised with true when the action's button is chosen.
        internal event EventHandler<bool> Answered;

        public string Heading
        {
            get => HeadingText.Text;
            set
            {
                HeadingText.Text = value;
                HeadingRow.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        public string Message
        {
            get => MessageText.Text;
            set
            {
                MessageText.Text = value;
                SelectableMessage.Text = value;
            }
        }

        public IReadOnlyList<string> Details
        {
            get => DetailList.ItemsSource as IReadOnlyList<string>;
            set
            {
                bool any = value is { Count: > 0 };
                DetailList.ItemsSource = value;
                DetailList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                // The details follow the message after the gap between a heading and its content.
                if (any)
                {
                    MessageText.SetResourceReference(MarginProperty, "HeadingContentGap");
                }
                else
                {
                    MessageText.ClearValue(MarginProperty);
                }
            }
        }

        public string ConfirmText
        {
            get => ConfirmButton.Content as string;
            set => ConfirmButton.Content = value;
        }

        // The label of the button between the action's and Cancel, which shows only with a label.
        public string DeclineText
        {
            get => DeclineButton.Content as string;
            set
            {
                DeclineButton.Content = value;
                DeclineButton.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
                SpaceButtons();
            }
        }

        public bool CanCancel
        {
            get => CancelButton.Visibility == Visibility.Visible;
            set
            {
                CancelButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
                SpaceButtons();
            }
        }

        public bool IsDestructive
        {
            get => _isDestructive;
            set
            {
                _isDestructive = value;
                if (value)
                {
                    ConfirmButton.SetResourceReference(StyleProperty, "DangerButtonStyle");
                }
                else
                {
                    ConfirmButton.ClearValue(StyleProperty);
                }
            }
        }

        // A message's text is a read-only text box, so people can select and copy it, and long text scrolls. A
        // confirmation's short message is plain text.
        public bool IsMessageSelectable
        {
            get => SelectableMessage.Visibility == Visibility.Visible;
            set
            {
                SelectableMessage.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
                MessageText.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        // A message's technical text, such as an exception's stack trace, under Details, which is closed until people
        // open it. Without technical text, Details doesn't show.
        public string TechnicalDetails
        {
            get => TechnicalText.Text;
            set
            {
                TechnicalText.Text = value ?? string.Empty;
                TechnicalDisclosure.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        public bool IsTechnicalDetailsExpanded
        {
            get => TechnicalDisclosure.IsExpanded;
            set => TechnicalDisclosure.IsExpanded = value;
        }

        // The icon before the heading, in Styles/Status.xaml's shapes and the colors of their meanings: a cross for an
        // error, a warning sign for a warning, an i for information and a question mark for a question. None has no
        // icon.
        public MessageBoxImage Severity
        {
            get => _severity;
            set
            {
                _severity = value;
                (string geometry, string brush) = value switch
                {
                    MessageBoxImage.Error => ("ProblemIconGeometry", "ErrorTextBrush"),
                    MessageBoxImage.Warning => ("AttentionIconGeometry", "WarningTextBrush"),
                    MessageBoxImage.Information => ("InformationIconGeometry", "AccentBrush"),
                    MessageBoxImage.Question => ("QuestionIconGeometry", "AccentBrush"),
                    _ => (null, null),
                };
                if (geometry == null)
                {
                    SeverityIcon.ClearValue(Path.DataProperty);
                    SeverityIcon.ClearValue(Shape.FillProperty);
                    SeverityIcon.Visibility = Visibility.Collapsed;
                    return;
                }

                SeverityIcon.SetResourceReference(Path.DataProperty, geometry);
                SeverityIcon.SetResourceReference(Shape.FillProperty, brush);
                SeverityIcon.Visibility = Visibility.Visible;
            }
        }

        // The buttons shown, in order.
        internal IReadOnlyList<Button> ShownButtons =>
            new[] { ConfirmButton, DeclineButton, CancelButton }.Where(button => button.Visibility == Visibility.Visible).ToArray();

        // Each button but the last is followed by the gap between buttons.
        private void SpaceButtons()
        {
            IReadOnlyList<Button> shown = ShownButtons;
            for (int index = 0; index < shown.Count; index++)
            {
                if (index < shown.Count - 1)
                {
                    shown[index].SetResourceReference(MarginProperty, "InlineGap");
                }
                else
                {
                    shown[index].ClearValue(MarginProperty);
                }
            }
        }

        private void Confirm_Click(object sender, RoutedEventArgs e) => Answered?.Invoke(this, true);
    }
}
