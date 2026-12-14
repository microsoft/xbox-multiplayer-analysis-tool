// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace XMAT
{
    // The new look's labels for a message's buttons, each saying what its answer does (BUTTON-1): Action labels Yes or
    // OK, such as "Restart as administrator", and Decline labels No, such as "Don't save". A question's No says Cancel
    // unless Decline says otherwise, and then Esc and closing the window answer No, as Cancel does (DIALOG-1). A Decline
    // label makes No a choice of its own, such as "Leave it on", so the question must be answered, as in Windows. A
    // notice's only button says Close. IsDestructive marks a question that confirms an action that can't be undone: its
    // button is red, and the answer that changes nothing is the default (DIALOG-1). The original look keeps the Windows
    // message box's OK, Yes and No.
    internal sealed record MessageLabels(string Action, string Decline = null, bool IsDestructive = false);

    // Technical text that a message carries, such as an exception's ToString() or a stack trace. The new look shows it
    // under Details, closed until people open it, in the code font, and shows Summary as the message when the message's
    // text includes the technical text. The Windows message box shows the message's text, as it always has.
    internal sealed record MessageDetails(string Text, string Summary = null);

    // A message or a question, as MessageBox.Show asks it. Every message XMAT shows goes through Show (DIALOG-2), which
    // takes MessageBox.Show's parameters, labels for the new look's buttons and any technical details, and returns its
    // results. The new look shows it in a ConfirmPanel: an icon for its severity before the caption, the text, which
    // people can select and copy, the technical details under Details, and the buttons, each with an access key, with
    // MessageBox's keys and sound. The original look keeps the Windows message box (DIALOG-1), and so does a message that
    // can't show in the new look: one before MainWindow sets the look, without the application or its resources, or
    // whose window fails before it is on screen.
    internal sealed class MessageWindow : Window
    {
        private const string CopyRule = "---------------------------";

        private bool _discarded;

        internal MessageWindow(
            string message, string caption, MessageBoxButton button, MessageBoxImage severity,
            MessageBoxResult defaultResult = MessageBoxResult.None, MessageLabels labels = null, MessageDetails details = null)
        {
            Message = details?.Summary ?? message ?? string.Empty;
            Details = string.IsNullOrEmpty(details?.Text) ? null : details.Text;
            Caption = caption ?? string.Empty;
            Severity = severity;
            Panel = new ConfirmPanel
            {
                Heading = Caption,
                Message = Message,
                IsMessageSelectable = true,
                TechnicalDetails = Details,
                Severity = severity,
                IsDestructive = labels?.IsDestructive == true,
            };
            Choices = ArrangeButtons(Panel, button, labels)
                .Select(choice => (choice.Button, choice.Result, Label: (string)choice.Button.Content))
                .ToArray();
            GiveAccessKeys(Choices);
            EscapeResult = button switch
            {
                MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
                MessageBoxButton.YesNo => NoSaysCancel(labels) ? MessageBoxResult.No : MessageBoxResult.None,
                _ => MessageBoxResult.OK,
            };

            // As MessageBox, a default that isn't one of the buttons is the first button. A question about an action that
            // can't be undone defaults to the answer that changes nothing.
            MessageBoxResult chosen = labels?.IsDestructive == true
                ? (button == MessageBoxButton.YesNo ? MessageBoxResult.No : EscapeResult)
                : defaultResult;
            DefaultButton = Choices.FirstOrDefault(choice => choice.Result == chosen).Button ?? Choices[0].Button;
            foreach ((Button choice, MessageBoxResult result, _) in Choices)
            {
                choice.IsDefault = choice == DefaultButton;
                choice.IsCancel = false;
                choice.Click += (_, _) => Answer(result);
            }

            Title = Caption;
            Content = Panel;
            ConfirmWindow.UseDialogSettings(this);
            AutomationProperties.SetName(this, Caption);
            AutomationProperties.SetHelpText(this, Message);
            AutomationProperties.SetIsDialog(this, true);
            Loaded += (_, _) => DefaultButton.Focus();
        }

        // How long a caller on another thread waits for the UI thread to start showing its message. The UI thread may be
        // waiting for that caller, so after this the caller shows the Windows message box itself.
        internal static TimeSpan UiStartTimeout { get; set; } = TimeSpan.FromSeconds(2);

        // Test seams: how the new look's window shows, by default with its sound and modally, and the Windows message box,
        // by default MessageBox.Show with the same parameters.
        internal static Func<MessageWindow, MessageBoxResult> ShowModal { get; set; }

        internal static Func<Window, string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult, MessageBoxResult>
            ShowInWindows { get; set; }

        // Test seam: where Ctrl+C puts the message, by default the clipboard.
        internal Action<string> CopyText { get; set; }

        internal ConfirmPanel Panel { get; }

        // The message the window shows: the caller's text, or the summary of a text that includes its details.
        internal string Message { get; }

        // The technical text under Details, or null without it.
        internal string Details { get; }

        internal string Caption { get; }

        internal MessageBoxImage Severity { get; }

        // The buttons in order, with their answers and their labels, which their content shows with an access key.
        internal IReadOnlyList<(Button Button, MessageBoxResult Result, string Label)> Choices { get; }

        internal Button DefaultButton { get; }

        // What Esc and closing the window answer: OK for a notice, Cancel where there is a Cancel, and No where No says
        // Cancel. A question whose Yes and No are both choices, such as "Turn off proxy" and "Leave it on", or the Windows
        // message box's Yes and No, gets nothing: one of them must be chosen.
        internal MessageBoxResult EscapeResult { get; }

        internal MessageBoxResult Result { get; private set; }

        internal bool IsAnswered { get; private set; }

        // Whether the window has been on screen: its content has rendered.
        internal bool HasRendered { get; private set; }

        internal static MessageBoxResult Show(
            string text, string caption = "", MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None,
            MessageLabels labels = null, MessageDetails details = null, bool onCallingThread = false) =>
            Show(null, text, caption, button, icon, defaultResult, labels, details, onCallingThread);

        // OWNER may be null, as for MessageBox.Show without one: the message then centers on the application's active
        // window, then its main window. A caller on another thread waits while the UI thread shows its message, unless
        // onCallingThread says it must not wait, as a crash's message on the crashing thread, which still holds its locks:
        // the Windows message box then shows the message on the caller's thread.
        internal static MessageBoxResult Show(
            Window owner, string text, string caption = "", MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None,
            MessageLabels labels = null, MessageDetails details = null, bool onCallingThread = false)
        {
            if (!LookState.Current.IsNewLook)
            {
                return ShowWindowsMessageBox(owner, text, caption, button, icon, defaultResult);
            }

            Dispatcher dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || (onCallingThread && !dispatcher.CheckAccess()))
            {
                return ShowWindowsMessageBox(owner?.CheckAccess() == true ? owner : null, text, caption, button, icon, defaultResult);
            }

            return dispatcher.CheckAccess()
                ? ShowOnUiThread(owner, text, caption, button, icon, defaultResult, labels, details)
                : ShowFromAnotherThread(dispatcher, owner, text, caption, button, icon, defaultResult, labels, details);
        }

        // The message as the Windows message box copies it: its caption, text and buttons between dashed lines. The
        // technical details follow the text.
        internal string CopiedText()
        {
            var text = new StringBuilder()
                .AppendLine(CopyRule).AppendLine(Caption)
                .AppendLine(CopyRule).AppendLine(Message);
            if (Details != null)
            {
                text.AppendLine().AppendLine(Details);
            }

            text.AppendLine(CopyRule);
            foreach ((_, _, string label) in Choices)
            {
                text.Append(label).Append("   ");
            }

            return text.AppendLine().AppendLine(CopyRule).ToString();
        }

        internal void CopyMessage()
        {
            try
            {
                (CopyText ?? Clipboard.SetText)(CopiedText());
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // Another application holds the clipboard; the message stays on screen to copy again.
            }
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (e.Handled)
            {
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (EscapeResult != MessageBoxResult.None)
                {
                    Answer(EscapeResult);
                }
            }
            else if ((e.Key is Key.C or Key.Insert) && Keyboard.Modifiers == ModifierKeys.Control &&
                e.OriginalSource is not TextBox { SelectionLength: > 0 })
            {
                // Ctrl+C copies a selection in the text or the details, and otherwise the whole message.
                e.Handled = true;
                CopyMessage();
            }
        }

        // Closing the window answers as Esc does. A question that must be answered stays open, unless XMAT itself is
        // closing or the window is discarded.
        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (IsAnswered || _discarded || e.Cancel)
            {
                return;
            }

            if (EscapeResult == MessageBoxResult.None)
            {
                e.Cancel = true;
                return;
            }

            Result = EscapeResult;
            IsAnswered = true;
        }

        // As in the Windows message box, a question that must be answered has no Close in its title bar.
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (EscapeResult == MessageBoxResult.None)
            {
                IntPtr menu = NativeMethods.GetSystemMenu(new WindowInteropHelper(this).Handle, false);
                if (menu != IntPtr.Zero)
                {
                    NativeMethods.EnableMenuItem(menu, NativeMethods.CloseCommand, NativeMethods.ByCommand | NativeMethods.Grayed);
                }
            }
        }

        protected override void OnContentRendered(EventArgs e)
        {
            HasRendered = true;
            base.OnContentRendered(e);
        }

        private void Answer(MessageBoxResult result)
        {
            Result = result;
            IsAnswered = true;
            Close();
        }

        // Closes the window without an answer: when it failed before it was on screen, as the Windows message box shows
        // the message instead, or when its dialog's loop ended with an exception that goes on.
        private void Discard()
        {
            _discarded = true;
            try
            {
                Close();
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // The window never showed, or is already gone.
            }
        }

        // Labels BUTTON's buttons in the panel, in MessageBox's order: OK or Yes on the action's button, No on the
        // decline button, and Cancel on Cancel.
        private static IReadOnlyList<(Button Button, MessageBoxResult Result)> ArrangeButtons(
            ConfirmPanel panel, MessageBoxButton button, MessageLabels labels)
        {
            static string Text(string key) => Localization.GetLocalizedString(key);
            string action = labels?.Action;
            switch (button)
            {
                case MessageBoxButton.OKCancel:
                    panel.ConfirmText = action ?? Text("MESSAGE_OK");
                    return new[] { (panel.ConfirmButton, MessageBoxResult.OK), (panel.CancelButton, MessageBoxResult.Cancel) };

                case MessageBoxButton.YesNo:
                    panel.ConfirmText = action ?? Text("MESSAGE_YES");
                    panel.DeclineText = labels?.Decline ?? Text(NoSaysCancel(labels) ? "CANCEL" : "MESSAGE_NO");
                    panel.CanCancel = false;
                    return new[] { (panel.ConfirmButton, MessageBoxResult.Yes), (panel.DeclineButton, MessageBoxResult.No) };

                case MessageBoxButton.YesNoCancel:
                    panel.ConfirmText = action ?? Text("MESSAGE_YES");
                    panel.DeclineText = labels?.Decline ?? Text("MESSAGE_NO");
                    return new[]
                    {
                        (panel.ConfirmButton, MessageBoxResult.Yes),
                        (panel.DeclineButton, MessageBoxResult.No),
                        (panel.CancelButton, MessageBoxResult.Cancel),
                    };

                default:
                    panel.ConfirmText = action ?? Text("MESSAGE_CLOSE");
                    panel.CanCancel = false;
                    return new[] { (panel.ConfirmButton, MessageBoxResult.OK) };
            }
        }

        // Whether a question's No says Cancel: its action has a label and its decline doesn't, so No is no choice of its
        // own and cancels.
        private static bool NoSaysCancel(MessageLabels labels) => labels?.Action != null && labels.Decline == null;

        // Gives each button an access key, as the Windows message box's &Yes and &No: the first letter of its label that
        // no button before it took, marked with an underscore, and a label's own underscores doubled, so they show. The
        // letter answers with Alt, and without it while focus is on a button or in the read-only text, which leaves typed
        // letters to the access keys (AccessKeyManager).
        private static void GiveAccessKeys(IEnumerable<(Button Button, MessageBoxResult Result, string Label)> choices)
        {
            var taken = new HashSet<char>();
            foreach ((Button button, _, string label) in choices)
            {
                var content = new StringBuilder();
                bool marked = false;
                foreach (char character in label ?? string.Empty)
                {
                    if (!marked && char.IsLetter(character) && taken.Add(char.ToUpperInvariant(character)))
                    {
                        content.Append('_');
                        marked = true;
                    }
                    else if (character == '_')
                    {
                        content.Append('_');
                    }

                    content.Append(character);
                }

                button.Content = content.ToString();
            }
        }

        // On the application's UI thread: the new look's window, centered on its owner. The Windows message box shows the
        // message instead when the look isn't set or its resources aren't loaded, and when the window fails before it is
        // on screen, so a message, a crash's included, always shows.
        private static MessageBoxResult ShowOnUiThread(
            Window owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult, MessageLabels labels, MessageDetails details)
        {
            Application application = Application.Current;
            owner = application == null ? (IsShown(owner) ? owner : null) : OwnerFor(application, owner);
            if (application == null || !CanShowNewLook(application))
            {
                return ShowWindowsMessageBox(owner, text, caption, button, icon, defaultResult);
            }

            MessageWindow window = null;
            try
            {
                window = new MessageWindow(text, caption, button, icon, defaultResult, labels, details);
                if (owner != null)
                {
                    window.Owner = owner;
                }
                else
                {
                    window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    window.ShowInTaskbar = true;
                }

                return (ShowModal ?? ShowWithSound)(window);
            }
            catch (Exception) when (window?.HasRendered == true)
            {
                // Once the window is on screen, an exception comes from its dialog's loop, which runs other code too, such
                // as a callback or an async continuation that failed. It isn't the message's, so the window closes and the
                // exception goes on, as it would have without the message.
                window.Discard();
                throw;
            }
            catch (Exception exception)
            {
                // The window failed before it was on screen, so the Windows message box shows the message instead, unless
                // it was answered. Once the window was showing, the dialog's loop may have run other code, whose exception
                // this may be, so it goes on after the message, as a fatal one does.
                bool showing = window?.IsVisible == true;
                bool answered = window?.IsAnswered == true;
                if (!answered)
                {
                    window?.Discard();
                }

                LogBestEffort($"A message could not show in the new look: {exception}");
                MessageBoxResult result = answered
                    ? window.Result
                    : ShowWindowsMessageBox(owner, text, caption, button, icon, defaultResult);
                if (showing || ExceptionUtilities.IsFatal(exception))
                {
                    throw;
                }

                return result;
            }
        }

        // A caller on another thread waits while the UI thread shows its message. When the UI thread doesn't start it in
        // time, it may be waiting for this caller, so the caller shows the Windows message box itself instead.
        private static MessageBoxResult ShowFromAnotherThread(
            Dispatcher dispatcher, Window owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult, MessageLabels labels, MessageDetails details)
        {
            DispatcherOperation<MessageBoxResult> operation = dispatcher.InvokeAsync(
                () => ShowOnUiThread(owner, text, caption, button, icon, defaultResult, labels, details),
                DispatcherPriority.Send);
            try
            {
                if (operation.Wait(UiStartTimeout) == DispatcherOperationStatus.Pending && operation.Abort())
                {
                    return ShowWindowsMessageBox(null, text, caption, button, icon, defaultResult);
                }

                operation.Wait();
            }
            catch (OperationCanceledException) when (operation.Status == DispatcherOperationStatus.Aborted)
            {
                return ShowWindowsMessageBox(null, text, caption, button, icon, defaultResult);
            }

            // An exception that goes on from the UI thread's window goes on here.
            return operation.Status == DispatcherOperationStatus.Completed
                ? operation.Task.GetAwaiter().GetResult()
                : ShowWindowsMessageBox(null, text, caption, button, icon, defaultResult);
        }

        private static MessageBoxResult ShowWithSound(MessageWindow window)
        {
            SoundFor(window.Severity).Play();
            window.ShowDialog();
            return window.Result;
        }

        // The Windows message box, as MessageBox.Show shows it: owned by OWNER, or without one by the thread's active
        // window.
        private static MessageBoxResult ShowWindowsMessageBox(
            Window owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult)
        {
            if (ShowInWindows != null)
            {
                return ShowInWindows(owner, text, caption, button, icon, defaultResult);
            }

            return owner == null
                ? MessageBox.Show(text, caption, button, icon, defaultResult)
                : MessageBox.Show(owner, text, caption, button, icon, defaultResult);
        }

        // Whether the user's look is the new one and the application holds its resources, with a theme's colors.
        private static bool CanShowNewLook(Application application) =>
            LookState.Current.IsNewLook && LookState.Current.IsChosen &&
            application.TryFindResource("SurfacePanelBrush") is Brush &&
            application.TryFindResource("DialogInset") is Thickness &&
            application.TryFindResource("SectionTitleStyle") is Style;

        // The window a message centers on: the caller's when it is shown, or else the application's active window, then
        // its main window.
        private static Window OwnerFor(Application application, Window owner)
        {
            if (IsShown(owner))
            {
                return owner;
            }

            return application.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive && IsShown(window)) ??
                (IsShown(application.MainWindow) ? application.MainWindow : null);
        }

        private static bool IsShown(Window window) =>
            window != null && window.CheckAccess() && window.IsVisible && new WindowInteropHelper(window).Handle != IntPtr.Zero;

        // The sound that the Windows message box plays for SEVERITY.
        private static SystemSound SoundFor(MessageBoxImage severity) => severity switch
        {
            MessageBoxImage.Error => SystemSounds.Hand,
            MessageBoxImage.Warning => SystemSounds.Exclamation,
            MessageBoxImage.Information => SystemSounds.Asterisk,
            MessageBoxImage.Question => SystemSounds.Question,
            _ => SystemSounds.Beep,
        };

        private static void LogBestEffort(string message)
        {
            try
            {
                PublicUtilities.AppLog(LogLevel.ERROR, message);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // The message has shown; a log that can't be written doesn't change that.
            }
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
            internal static extern int EnableMenuItem(IntPtr menu, uint item, uint enable);
        }
    }
}
