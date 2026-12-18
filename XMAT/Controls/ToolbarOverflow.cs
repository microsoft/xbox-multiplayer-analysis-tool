// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace XMAT
{
    // Behavior shared with the original look's toolbar overflow menu.
    public static class ToolbarOverflow
    {
        // WPF does not restore focus when Escape originates inside a nested overflow control.
        public static readonly DependencyProperty ReturnsOnEscapeProperty = DependencyProperty.RegisterAttached(
            "ReturnsOnEscape", typeof(bool), typeof(ToolbarOverflow), new PropertyMetadata(false, ReturnsOnEscapeChanged));

        public static readonly DependencyProperty SuppressOrphanSeparatorsProperty = DependencyProperty.RegisterAttached(
            "SuppressOrphanSeparators", typeof(bool), typeof(ToolbarOverflow),
            new PropertyMetadata(false, SuppressOrphanSeparatorsChanged));

        private static readonly DependencyProperty TrackerProperty = DependencyProperty.RegisterAttached(
            "Tracker", typeof(SeparatorTracker), typeof(ToolbarOverflow));

        private static readonly DependencyProperty ObservedOverflowProperty = DependencyProperty.RegisterAttached(
            "ObservedOverflow", typeof(bool), typeof(ToolbarOverflow),
            new PropertyMetadata(false, ObservedItemChanged));

        private static readonly DependencyProperty ObservedVisibilityProperty = DependencyProperty.RegisterAttached(
            "ObservedVisibility", typeof(Visibility), typeof(ToolbarOverflow),
            new PropertyMetadata(Visibility.Visible, ObservedItemChanged));

        private static readonly DependencyPropertyKey IsOrphanSeparatorPropertyKey =
            DependencyProperty.RegisterAttachedReadOnly(
                "IsOrphanSeparator", typeof(bool), typeof(ToolbarOverflow), new PropertyMetadata(false));

        public static readonly DependencyProperty IsOrphanSeparatorProperty =
            IsOrphanSeparatorPropertyKey.DependencyProperty;

        public static string MoreText => Localization.GetLocalizedString("TOOLBAR_MORE_ACTIONS");

        public static bool GetReturnsOnEscape(DependencyObject element) => (bool)element.GetValue(ReturnsOnEscapeProperty);

        public static void SetReturnsOnEscape(DependencyObject element, bool value) =>
            element.SetValue(ReturnsOnEscapeProperty, value);

        public static bool GetSuppressOrphanSeparators(DependencyObject element) =>
            (bool)element.GetValue(SuppressOrphanSeparatorsProperty);

        public static void SetSuppressOrphanSeparators(DependencyObject element, bool value) =>
            element.SetValue(SuppressOrphanSeparatorsProperty, value);

        public static bool GetIsOrphanSeparator(DependencyObject element) =>
            (bool)element.GetValue(IsOrphanSeparatorProperty);

        private static void ReturnsOnEscapeChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            if (element is not UIElement panel)
            {
                return;
            }
            panel.KeyDown -= Panel_KeyDown;
            if ((bool)e.NewValue)
            {
                panel.KeyDown += Panel_KeyDown;
            }
        }

        private static void SuppressOrphanSeparatorsChanged(
            DependencyObject element,
            DependencyPropertyChangedEventArgs e)
        {
            if (element is not ToolBar toolbar)
            {
                return;
            }
            if (toolbar.GetValue(TrackerProperty) is SeparatorTracker previous)
            {
                previous.Detach();
                toolbar.ClearValue(TrackerProperty);
            }
            if ((bool)e.NewValue)
            {
                var tracker = new SeparatorTracker(toolbar);
                toolbar.SetValue(TrackerProperty, tracker);
                tracker.Attach();
            }
        }

        private static void ObservedItemChanged(DependencyObject element, DependencyPropertyChangedEventArgs e) =>
            (element.GetValue(TrackerProperty) as SeparatorTracker)?.Refresh();

        private static void BindObservedProperty(UIElement item, DependencyProperty target, DependencyProperty source)
        {
            var binding = new Binding
            {
                Source = item,
                Path = new PropertyPath(source),
                Mode = BindingMode.OneWay,
            };
            BindingOperations.SetBinding(item, target, binding);
        }

        private static void ClearObservedProperty(UIElement item, DependencyProperty property) =>
            BindingOperations.ClearBinding(item, property);

        private static void SetIsOrphanSeparator(Separator separator, bool value)
        {
            if (GetIsOrphanSeparator(separator) != value)
            {
                separator.SetValue(IsOrphanSeparatorPropertyKey, value);
            }
        }

        // The button takes the focus before the menu closes, as a menu that closes with the focus in it drops the focus.
        private static void Panel_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled || e.Key != Key.Escape || sender is not FrameworkElement { TemplatedParent: ToolBar toolBar })
            {
                return;
            }
            if (toolBar.Template.FindName("OverflowButton", toolBar) is UIElement button)
            {
                button.Focus();
            }
            toolBar.SetCurrentValue(ToolBar.IsOverflowOpenProperty, false);
            e.Handled = true;
        }

        private sealed class SeparatorTracker
        {
            private readonly ToolBar _toolbar;
            private readonly HashSet<UIElement> _items = new();
            private INotifyCollectionChanged _collection;
            private bool _observing;

            internal SeparatorTracker(ToolBar toolbar) => _toolbar = toolbar;

            internal void Attach()
            {
                _toolbar.Loaded += Toolbar_Loaded;
                _toolbar.Unloaded += Toolbar_Unloaded;
                if (_toolbar.IsLoaded)
                {
                    Start();
                }
            }

            internal void Detach()
            {
                _toolbar.Loaded -= Toolbar_Loaded;
                _toolbar.Unloaded -= Toolbar_Unloaded;
                Stop();
            }

            internal void Refresh()
            {
                if (!_observing)
                {
                    return;
                }
                UIElement[] strip =
                    _toolbar.Items.OfType<UIElement>().Where(
                            item => item.Visibility == Visibility.Visible && !ToolBar.GetIsOverflowItem(item))
                        .ToArray();
                var grouped = new HashSet<Separator>();
                bool afterAction = false;
                for (int index = 0; index < strip.Length;)
                {
                    if (strip[index] is not Separator)
                    {
                        afterAction = true;
                        index++;
                        continue;
                    }
                    int first = index;
                    while (index < strip.Length && strip[index] is Separator)
                    {
                        index++;
                    }
                    if (afterAction && index < strip.Length)
                    {
                        grouped.Add((Separator)strip[first]);
                    }
                }
                foreach (Separator separator in _items.OfType<Separator>())
                {
                    SetIsOrphanSeparator(
                        separator,
                        separator.Visibility == Visibility.Visible && !grouped.Contains(separator));
                }
            }

            private void Start()
            {
                if (_observing)
                {
                    return;
                }
                _observing = true;
                _collection = (INotifyCollectionChanged)_toolbar.Items;
                _collection.CollectionChanged += Items_CollectionChanged;
                SynchronizeItems();
            }

            private void Stop()
            {
                if (_collection != null)
                {
                    _collection.CollectionChanged -= Items_CollectionChanged;
                    _collection = null;
                }
                foreach (UIElement item in _items.ToArray())
                {
                    Unobserve(item);
                }
                _items.Clear();
                _observing = false;
            }

            private void SynchronizeItems()
            {
                var current = _toolbar.Items.OfType<UIElement>().ToHashSet();
                foreach (UIElement item in _items.Where(item => !current.Contains(item)).ToArray())
                {
                    Unobserve(item);
                    _items.Remove(item);
                }
                foreach (UIElement item in current)
                {
                    if (_items.Add(item))
                    {
                        Observe(item);
                    }
                }
                Refresh();
            }

            private void Observe(UIElement item)
            {
                item.SetValue(TrackerProperty, this);
                BindObservedProperty(item, ObservedVisibilityProperty, UIElement.VisibilityProperty);
                BindObservedProperty(item, ObservedOverflowProperty, ToolBar.IsOverflowItemProperty);
            }

            private void Unobserve(UIElement item)
            {
                item.ClearValue(TrackerProperty);
                ClearObservedProperty(item, ObservedVisibilityProperty);
                ClearObservedProperty(item, ObservedOverflowProperty);
                if (item is Separator separator)
                {
                    SetIsOrphanSeparator(separator, false);
                }
            }

            private void Toolbar_Loaded(object sender, RoutedEventArgs e) => Start();

            private void Toolbar_Unloaded(object sender, RoutedEventArgs e)
            {
                if (!_toolbar.IsLoaded)
                {
                    Stop();
                }
            }

            private void Items_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e) =>
                SynchronizeItems();
        }
    }
}
