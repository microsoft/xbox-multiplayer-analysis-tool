// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    // R shortcuts invoke the same admitted actions as the Replay menu.
    public partial class CaptureConnectionView
    {
        private readonly HashSet<TextComposition> _replayKeyCompositions = new();

        // Test seam.
        [TestSeam]
        internal Func<ModifierKeys> ReadModifiers { get; set; } = () => Keyboard.Modifiers;

        [TestSeam]
        internal ContextMenu ReissueCountsMenu { get; private set; }

        private void InitializeReplayKeys()
        {
            ConnectionList.KeyDown += ConnectionList_KeyDown;
            var started = new TextCompositionEventHandler(ReplayKeyComposition_Started);
            ConnectionList.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, started, true);
            ConnectionList.AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, started, true);
            ConnectionList.AddHandler(
                TextCompositionManager.PreviewTextInputEvent,
                new TextCompositionEventHandler(ReplayKeyComposition_Completed),
                true);
            ConnectionList.AddHandler(
                Keyboard.LostKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(ReplayKeyComposition_FocusLost),
                true);
        }

        // Ignore repeats, controls/popups, unsupported modifiers, and IME/dead-key composition;
        // freeze selection on press.
        private void ConnectionList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled || e.IsRepeat || e.Key != Key.R || _replayKeyCompositions.Count > 0 ||
                !IsReplayKeySource(e.OriginalSource))
            {
                return;
            }

            ModifierKeys modifiers = ReadModifiers();
            if (modifiers is not (ModifierKeys.None or ModifierKeys.Shift))
            {
                return;
            }

            IReadOnlyList<ProxyConnectionModel> captures =
                ConnectionList.SelectedItems.OfType<ProxyConnectionModel>().FirstOrDefault() is { } selected
                    ? SelectionFor(selected)
                    : Array.Empty<ProxyConnectionModel>();
            if (modifiers == ModifierKeys.Shift)
            {
                e.Handled = OpenReissueCounts(captures, e.OriginalSource);
                return;
            }

            var request = new ReissueRequest(captures);
            if (WebServiceProxyCommands.Reissue.CanExecute(request, this))
            {
                e.Handled = true;
                WebServiceProxyCommands.Reissue.Execute(request, this);
            }
        }

        private bool IsReplayKeySource(object source) =>
            ReferenceEquals(source, ConnectionList) ||
            ReferenceEquals(
                ItemsControl.ItemsControlFromItemContainer(source switch
                {
                    DataGridRow row => row,
                    DataGridCell cell => DataGridRow.GetRowContainingElement(cell),
                    _ => null,
                }),
                ConnectionList);

        // Shift+R reuses menu count items and returns focus to the invoking row.
        private bool OpenReissueCounts(IReadOnlyList<ProxyConnectionModel> captures, object source)
        {
            MenuItem[] counts = ReissueCounts
                .Select(count => ReissueItem(captures, null, count, false, false, "REPLAY_REISSUE_TIMES", count))
                .ToArray();
            if (!WebServiceProxyCommands.Reissue.CanExecute(counts[0].CommandParameter, this))
            {
                return false;
            }

            string name = Localization.GetLocalizedString("REPLAY_REISSUE_SEVERAL");
            var menu = new ContextMenu();
            AutomationProperties.SetName(menu, name);
            if (LookState.Current.IsNewLook)
            {
                GroupedMenu.AddGroup(menu, name, null);
            }

            foreach (MenuItem item in counts)
            {
                menu.Items.Add(item);
            }

            DataGridRow row = source as DataGridRow ??
                (source is DataGridCell cell ? DataGridRow.GetRowContainingElement(cell) : null);
            menu.PlacementTarget = (UIElement)row ?? ConnectionList;
            menu.Placement = row != null ? PlacementMode.Bottom : PlacementMode.Relative;
            // A popup's target keeps it until the target changes, so a closed menu lets go of its row.
            menu.Closed += (_, _) =>
            {
                menu.ClearValue(ContextMenu.PlacementTargetProperty);
                if (ReferenceEquals(ReissueCountsMenu, menu))
                {
                    ReissueCountsMenu = null;
                }
            };
            GroupedMenu.ApplyLook(menu);
            ReissueCountsMenu = menu;
            menu.IsOpen = true;
            return true;
        }

        // New-look key text uses the description lane.
        // WPF rejects unmodified letter KeyGestures, so converters supply it.
        private static MenuItem WithReplayKey(MenuItem item, ModifierKeys modifiers)
        {
            string key = new KeyConverter().ConvertToString(null, CultureInfo.CurrentUICulture, Key.R);
            if (modifiers != ModifierKeys.None)
            {
                string held = new ModifierKeysConverter().ConvertToString(null, CultureInfo.CurrentUICulture, modifiers);
                key = held + "+" + key;
            }

            AutomationProperties.SetAcceleratorKey(item, key);
            if (LookState.Current.IsNewLook)
            {
                MenuRow.SetDescription(item, key);
                item.ClearValue(AutomationProperties.HelpTextProperty);
            }
            else
            {
                item.InputGestureText = key;
            }

            return item;
        }

        // Only compositions that outlive their start/update suppress the shortcut.
        private void ReplayKeyComposition_Started(object sender, TextCompositionEventArgs e)
        {
            if (e.TextComposition is { AutoComplete: TextCompositionAutoComplete.Off } composition)
            {
                _replayKeyCompositions.Add(composition);
            }
        }

        private void ReplayKeyComposition_Completed(object sender, TextCompositionEventArgs e)
        {
            if (e.TextComposition != null)
            {
                _replayKeyCompositions.Remove(e.TextComposition);
            }
        }

        // Moving focus clears any unfinished composition at the old element.
        private void ReplayKeyComposition_FocusLost(object sender, KeyboardFocusChangedEventArgs e) =>
            _replayKeyCompositions.Clear();
    }
}
