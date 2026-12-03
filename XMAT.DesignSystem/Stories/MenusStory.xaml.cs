// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace XMAT.DesignSystem
{
    public partial class MenusStory : Story
    {
        public MenusStory()
        {
            InitializeComponent();
            SessionMenu = BuildSessionMenu();
            ContextMenuExample.Content = Opener("Open the traffic table's menu", SessionMenu);

            // MENU-1: a menu filled in code, the way the composer fills its History menu, with the app's menu and without
            // it.
            ContextMenu appMenu = BuildHistoryMenu();
            GroupedMenu.ApplyLook(appMenu);
            AppMenuExample.Content = Opener("Open the menu", appMenu);
            UnstyledMenuExample.Content = Opener("Open the menu", BuildHistoryMenu());
        }

        // The context menu the example opens.
        internal ContextMenu SessionMenu { get; }

        // A button that opens MENU below it when selected, and when right-clicked.
        private static Button Opener(string label, ContextMenu menu)
        {
            var opener = new Button { Content = label, ContextMenu = menu, HorizontalAlignment = HorizontalAlignment.Left };
            opener.Click += (_, _) =>
            {
                menu.PlacementTarget = opener;
                menu.Placement = PlacementMode.Bottom;
                menu.IsOpen = true;
            };
            return opener;
        }

        private static ContextMenu BuildHistoryMenu()
        {
            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = "Local PC #42, 14:02:11: GET https://api.example.com/sessions/42, HTTP 200" });
            menu.Items.Add(new MenuItem { Header = "Local PC #38, 14:01:57: POST https://api.example.com/sessions, HTTP 201" });
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Clear history" });
            return menu;
        }

        // The traffic table's menu for a request, with the app's labels, built with GroupedMenu on the new look's
        // surface. One row is unavailable, as Delete unselected is when every session is selected.
        private static ContextMenu BuildSessionMenu()
        {
            var menu = new ContextMenu();
            menu.SetResourceReference(StyleProperty, GroupedMenu.SurfaceStyleKey);

            GroupedMenu.AddGroup(menu, Text("MENU_GROUP_PROCESS"), "GameClient.exe");
            menu.Items.Add(GroupedMenu.Item(Text("MENU_SHOW_ONLY_PROCESS"), MenuGlyphs.Filter));
            menu.Items.Add(GroupedMenu.Item(Text("MENU_HIDE_PROCESS"), MenuGlyphs.Hide));

            GroupedMenu.AddGroup(menu, Text("MENU_GROUP_HOST"), "api.example.com");
            menu.Items.Add(GroupedMenu.Item(Text("MENU_ADD_TO_BLOCK_LIST"), MenuGlyphs.Block));
            MenuItem bypass = GroupedMenu.Item(Text("MENU_ADD_TO_BYPASS_LIST"), MenuGlyphs.Bypass);
            MenuRow.SetDescription(bypass, Text("MENU_BYPASS_DESCRIPTION"));
            menu.Items.Add(bypass);
            menu.Items.Add(GroupedMenu.Note(Localization.GetLocalizedString("MENU_ALSO_BLOCKED_BY", "*.example.com")));
            menu.Items.Add(GroupedMenu.Item(Text("MENU_MANAGE_HOST_LISTS"), MenuGlyphs.Settings));

            GroupedMenu.AddGroup(menu, Text("MENU_GROUP_SESSIONS"), null);
            menu.Items.Add(GroupedMenu.Item(Text("MENU_EXPORT_SELECTED"), MenuGlyphs.Export));
            MenuItem deleteUnselected = GroupedMenu.Item(Text("MENU_DELETE_UNSELECTED"), MenuGlyphs.Delete);
            deleteUnselected.IsEnabled = false;
            menu.Items.Add(deleteUnselected);
            return menu;
        }

        private static string Text(string key) => Localization.GetLocalizedString(key);
    }
}
