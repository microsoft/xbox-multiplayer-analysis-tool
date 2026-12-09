// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace XMAT
{
    // A toolbar that both looks share, with its items in another order or with other dividers in each look. Its XAML
    // gives the new look's items in order, and code gives the original look's. The toolbar shows its look's items and
    // rearranges them when the look changes, so the Tab order follows the order shown. In the new look, a divider shows
    // only between two items that show: exactly one separates each pair of neighbors, and none starts or ends the
    // toolbar.
    internal sealed class LookToolbar
    {
        // An item's visibility, bound so that the new look's dividers follow it.
        private static readonly DependencyProperty ShownProperty = DependencyProperty.RegisterAttached(
            "Shown", typeof(Visibility), typeof(LookToolbar), new PropertyMetadata(Visibility.Visible, OnShownChanged));

        // The arrangement of the toolbar that an item is in.
        private static readonly DependencyProperty ArrangementProperty = DependencyProperty.RegisterAttached(
            "Arrangement", typeof(LookToolbar), typeof(LookToolbar));

        private readonly ToolBar _toolbar;
        private readonly UIElement[] _newItems;
        private readonly UIElement[] _originalItems;

        private LookToolbar(ToolBar toolbar, UIElement[] originalItems)
        {
            _toolbar = toolbar;
            _newItems = toolbar.Items.Cast<UIElement>().ToArray();
            _originalItems = originalItems;
        }

        // Shows TOOLBAR's items in the look's order, now and whenever the look changes: in the new look as its XAML gives
        // them, and in the original look as ORIGINALITEMS, the same items, each once, with dividers made by Divider.
        internal static void Arrange(ToolBar toolbar, params UIElement[] originalItems)
        {
            var arrangement = new LookToolbar(toolbar, originalItems);
            if (originalItems.Distinct().Count() != originalItems.Length ||
                !Actions(originalItems).ToHashSet().SetEquals(Actions(arrangement._newItems)))
            {
                throw new ArgumentException("The original look needs each of the toolbar's items once.", nameof(originalItems));
            }

            foreach (UIElement item in Actions(arrangement._newItems))
            {
                BindingOperations.SetBinding(item, ShownProperty, new Binding
                {
                    Path = new PropertyPath(UIElement.VisibilityProperty),
                    RelativeSource = RelativeSource.Self,
                    Mode = BindingMode.OneWay,
                });
                item.SetValue(ArrangementProperty, arrangement);
            }

            PropertyChangedEventManager.AddHandler(LookState.Current, arrangement.LookState_Changed, nameof(LookState.IsNewLook));
            arrangement.Show();
        }

        // A divider of the original look, shown while SHOWNWITH is, or always.
        internal static Separator Divider(UIElement shownWith = null)
        {
            var divider = new Separator();
            if (shownWith != null)
            {
                divider.SetBinding(UIElement.VisibilityProperty, new Binding
                {
                    Path = new PropertyPath(UIElement.VisibilityProperty),
                    Source = shownWith,
                    Mode = BindingMode.OneWay,
                });
            }

            return divider;
        }

        private static IEnumerable<UIElement> Actions(IEnumerable<UIElement> items) => items.Where(item => item is not Separator);

        private static void OnShownChanged(DependencyObject item, DependencyPropertyChangedEventArgs e) =>
            (item.GetValue(ArrangementProperty) as LookToolbar)?.ShowDividers();

        private void LookState_Changed(object sender, PropertyChangedEventArgs e) => Show();

        // Puts the look's items in the toolbar, moving only those out of place.
        private void Show()
        {
            UIElement[] items = LookState.Current.IsNewLook ? _newItems : _originalItems;
            ItemCollection shown = _toolbar.Items;
            for (int index = 0; index < items.Length; index++)
            {
                if (index < shown.Count && ReferenceEquals(shown[index], items[index]))
                {
                    continue;
                }

                if (shown.Contains(items[index]))
                {
                    shown.Remove(items[index]);
                }

                shown.Insert(index, items[index]);
            }

            while (shown.Count > items.Length)
            {
                shown.RemoveAt(items.Length);
            }

            ShowDividers();
        }

        // In the new look, only the first divider between each two items that show is visible.
        private void ShowDividers()
        {
            if (!LookState.Current.IsNewLook)
            {
                return;
            }

            Separator pending = null;
            bool afterItem = false;
            foreach (UIElement item in _newItems)
            {
                if (item is Separator divider)
                {
                    if (afterItem && pending == null)
                    {
                        pending = divider;
                    }
                    else
                    {
                        divider.Visibility = Visibility.Collapsed;
                    }
                }
                else if (item.Visibility == Visibility.Visible)
                {
                    if (pending != null)
                    {
                        pending.Visibility = Visibility.Visible;
                        pending = null;
                    }

                    afterItem = true;
                }
            }

            if (pending != null)
            {
                pending.Visibility = Visibility.Collapsed;
            }
        }
    }
}
