// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace XMAT.Tests
{
    // MENU-1: in the new look, text opens the app's text menu (Styles/Inputs.xaml) instead of WPF's own, whose light
    // chrome Dark's text can't be read on. The original look keeps WPF's menu.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class TextMenuTests
    {
        private static readonly ICommand[] Rows =
        {
            ApplicationCommands.Cut, ApplicationCommands.Copy, ApplicationCommands.Paste, ApplicationCommands.SelectAll,
        };

        private readonly CaptureUiApplicationFixture _application;

        public TextMenuTests(CaptureUiApplicationFixture application) => _application = application;

        // A text box, a read-only one such as the inspector's, the search box and an editable dropdown's text each open a
        // menu of their own on the app's menu surface, with Cut, Copy, Paste and Select all, which act on the control the
        // menu opened from: a row that can't is unavailable there. A box with its own menu keeps it.
        [Fact]
        public void TextControls_TakeTheAppsTextMenu()
        {
            _application.Run(window => InLook(newLook: true, () =>
            {
                window.Height = 600;
                var editable = new TextBox { Text = "editable text" };
                var readOnly = new TextBox { Text = "read-only text", IsReadOnly = true };
                readOnly.SetResourceReference(FrameworkElement.StyleProperty, "InspectorTextBoxStyle");
                var search = new SearchBox();
                var dropdown = new ComboBox { IsEditable = true, IsReadOnly = true, Text = "SRCIP" };
                var ownMenu = new ContextMenu();
                var owner = new TextBox { ContextMenu = ownMenu };
                WpfTestHost.Show(window, new StackPanel { Children = { editable, readOnly, search, dropdown, owner } });
                var dropdownText = (TextBox)dropdown.Template.FindName("PART_EditableTextBox", dropdown);
                (string Name, Control Control)[] controls =
                {
                    ("A text box", editable), ("A read-only text box", readOnly), ("The search box", search),
                    ("An editable dropdown's text", dropdownText),
                };

                object surface = Application.Current.FindResource("ContextMenuSurfaceStyle");
                var menus = new List<ContextMenu>();
                foreach ((string name, Control control) in controls)
                {
                    Assert.True(control.ContextMenu != null, $"MENU-1: {name} opens WPF's own menu.");
                    Assert.True(ReferenceEquals(control.ContextMenu.Style, surface), $"MENU-1: {name}'s menu isn't on the app's menu surface.");
                    Assert.True(Rows.SequenceEqual(control.ContextMenu.Items.OfType<MenuItem>().Select(item => item.Command)),
                        $"MENU-1: {name}'s menu doesn't have Cut, Copy, Paste and Select all.");
                    menus.Add(control.ContextMenu);
                }

                Assert.True(menus.Distinct().Count() == menus.Count, "MENU-1: text controls share a menu.");
                Assert.True(ReferenceEquals(ownMenu, owner.ContextMenu), "MENU-1: a box's own menu was replaced.");

                readOnly.SelectAll();
                Assert.True(new[] { false, true, false, true }.SequenceEqual(Open(readOnly)),
                    "MENU-1: a read-only box's menu offers Cut or Paste, or not Copy and Select all.");
                editable.Select(0, 8);
                bool[] rows = Open(editable);
                Assert.True(rows[0] && rows[1] && rows[3], "MENU-1: a text box's menu doesn't offer Cut, Copy and Select all.");
            }));
        }

        // The original look keeps WPF's own menu.
        [Fact]
        public void TheOriginalLook_KeepsWpfsTextMenu()
        {
            _application.Run(window => InLook(newLook: false, () =>
            {
                var box = new TextBox { Text = "text" };
                WpfTestHost.Show(window, new StackPanel { Children = { box } });

                Assert.Null(box.ContextMenu);
            }));
        }

        // Opens CONTROL's menu, as right-clicking it does, and says which of its rows are available.
        private static bool[] Open(Control control)
        {
            ContextMenu menu = control.ContextMenu;
            menu.PlacementTarget = control;
            menu.IsOpen = true;
            WpfTestHost.Pump();
            CommandManager.InvalidateRequerySuggested();
            WpfTestHost.Pump();
            bool[] available = menu.Items.OfType<MenuItem>().Select(item => item.IsEnabled).ToArray();
            menu.IsOpen = false;
            WpfTestHost.Pump();
            return available;
        }

        // Runs TEST with a look's resources, in the Light theme, as the application's, as XMAT has them; the test
        // application's own values that the look doesn't define stay. Then puts the test application's back.
        private static void InLook(bool newLook, Action test)
        {
            Application application = Application.Current;
            ResourceDictionary previous = application.Resources;
            bool wasNewLook = LookState.Current.IsNewLook;
            try
            {
                LookState.Current.IsNewLook = newLook;
                ResourceDictionary look = ThemeManager.CreateLook(newLook);
                ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                foreach (object key in previous.Keys.Cast<object>().Where(key => look[key] == null).ToList())
                {
                    look[key] = previous[key];
                }

                application.Resources = look;
                test();
            }
            finally
            {
                application.Resources = previous;
                LookState.Current.IsNewLook = wasNewLook;
            }
        }
    }
}
