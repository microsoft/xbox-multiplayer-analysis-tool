// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace XMAT
{
    public sealed class ToolbarStatusPanel : Panel
    {
        public static readonly DependencyProperty CanWrapProperty =
            DependencyProperty.Register(
                nameof(CanWrap),
                typeof(bool),
                typeof(ToolbarStatusPanel),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

        private static readonly DependencyProperty ToolbarHasOverflowItemsProperty =
            DependencyProperty.Register(
                "ToolbarHasOverflowItems",
                typeof(bool),
                typeof(ToolbarStatusPanel),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

        private double _statusWidth;
        private double _indicatorWidth;
        private ToolBar _overflowToolbar;

        public bool CanWrap
        {
            get => (bool)GetValue(CanWrapProperty);
            set => SetValue(CanWrapProperty, value);
        }

        internal bool IsStatusWrapped { get; private set; }

        protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
        {
            base.OnVisualChildrenChanged(visualAdded, visualRemoved);
            UpdateToolbarOverflowBinding();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            (ToolBar toolbar, FrameworkElement statuses, TextBlock indicator) = LayoutChildren();
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            statuses.Measure(unbounded);
            indicator.Measure(unbounded);
            double naturalStatuses =
                CanWrap ? DevicePixelExtent(statuses.DesiredSize.Width, statuses) : statuses.DesiredSize.Width;
            double naturalIndicator = CanWrap ? IndicatorNaturalWidth(indicator) : indicator.DesiredSize.Width;
            double availableWidth =
                double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, availableSize.Width);
            if (!CanWrap)
            {
                IsStatusWrapped = false;
                _statusWidth = naturalStatuses;
                _indicatorWidth = naturalIndicator;
                toolbar.Measure(
                    new Size(Math.Max(0, availableWidth - _statusWidth - _indicatorWidth), double.PositiveInfinity));
                return new Size(
                    double.IsInfinity(availableWidth)
                        ? toolbar.DesiredSize.Width + _statusWidth + _indicatorWidth
                        : Math.Min(availableWidth, toolbar.DesiredSize.Width + _statusWidth + _indicatorWidth),
                    Math.Max(
                        toolbar.DesiredSize.Height,
                        Math.Max(statuses.DesiredSize.Height, indicator.DesiredSize.Height)));
            }

            toolbar.Measure(new Size(availableWidth, double.PositiveInfinity));
            double naturalToolbar = toolbar.DesiredSize.Width;
            if (double.IsInfinity(availableWidth))
            {
                availableWidth = naturalToolbar + naturalStatuses + naturalIndicator;
            }
            IsStatusWrapped =
                toolbar.HasOverflowItems || naturalToolbar + naturalStatuses + naturalIndicator > availableWidth;

            if (!IsStatusWrapped)
            {
                _statusWidth = naturalStatuses;
                _indicatorWidth = naturalIndicator;
                return new Size(
                    Math.Min(availableWidth, toolbar.DesiredSize.Width + _statusWidth + _indicatorWidth),
                    Math.Max(
                        toolbar.DesiredSize.Height,
                        Math.Max(statuses.DesiredSize.Height, indicator.DesiredSize.Height)));
            }

            _indicatorWidth =
                Math.Min(naturalIndicator, Math.Max(availableWidth * 0.45, availableWidth - naturalStatuses));
            _indicatorWidth = Math.Clamp(_indicatorWidth, 0, availableWidth);
            _statusWidth = Math.Max(0, availableWidth - _indicatorWidth);
            statuses.Measure(new Size(_statusWidth, double.PositiveInfinity));
            indicator.Measure(new Size(_indicatorWidth, double.PositiveInfinity));
            return new Size(
                availableWidth,
                toolbar.DesiredSize.Height + Math.Max(statuses.DesiredSize.Height, indicator.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            (ToolBar toolbar, FrameworkElement statuses, TextBlock indicator) = LayoutChildren();
            double indicatorWidth = Math.Clamp(_indicatorWidth, 0, finalSize.Width);
            double statusWidth = Math.Clamp(_statusWidth, 0, Math.Max(0, finalSize.Width - indicatorWidth));
            if (!IsStatusWrapped)
            {
                double toolbarWidth = Math.Max(0, finalSize.Width - statusWidth - indicatorWidth);
                toolbar.Arrange(new Rect(0, 0, toolbarWidth, finalSize.Height));
                statuses.Arrange(
                    new Rect(finalSize.Width - indicatorWidth - statusWidth, 0, statusWidth, finalSize.Height));
                indicator.Arrange(new Rect(finalSize.Width - indicatorWidth, 0, indicatorWidth, finalSize.Height));
                return finalSize;
            }

            double toolbarHeight = toolbar.DesiredSize.Height;
            double statusHeight = Math.Max(statuses.DesiredSize.Height, indicator.DesiredSize.Height);
            toolbar.Arrange(new Rect(0, 0, finalSize.Width, toolbarHeight));
            statuses.Arrange(
                new Rect(finalSize.Width - indicatorWidth - statusWidth, toolbarHeight, statusWidth, statusHeight));
            indicator.Arrange(new Rect(finalSize.Width - indicatorWidth, toolbarHeight, indicatorWidth, statusHeight));
            return finalSize;
        }

        private void UpdateToolbarOverflowBinding()
        {
            ToolBar toolbar = InternalChildren.Count > 0 ? InternalChildren[0] as ToolBar : null;
            if (ReferenceEquals(toolbar, _overflowToolbar))
            {
                return;
            }
            if (_overflowToolbar != null)
            {
                BindingOperations.ClearBinding(this, ToolbarHasOverflowItemsProperty);
            }
            _overflowToolbar = toolbar;
            if (toolbar == null)
            {
                return;
            }
            var binding = new Binding
            {
                Source = toolbar,
                Path = new PropertyPath(ToolBar.HasOverflowItemsProperty),
                Mode = BindingMode.OneWay,
            };
            BindingOperations.SetBinding(this, ToolbarHasOverflowItemsProperty, binding);
        }

        private (ToolBar Toolbar, FrameworkElement Statuses, TextBlock Indicator) LayoutChildren()
        {
            if (InternalChildren.Count != 3 || InternalChildren[0] is not ToolBar toolbar ||
                InternalChildren[1] is not FrameworkElement statuses ||
                InternalChildren[2] is not TextBlock indicator)
            {
                throw new InvalidOperationException(
                    "ToolbarStatusPanel requires a ToolBar, a status group, and a TextBlock indicator.");
            }
            return (toolbar, statuses, indicator);
        }

        private static double IndicatorNaturalWidth(TextBlock indicator)
        {
            if (indicator.Visibility == Visibility.Collapsed)
            {
                return 0;
            }
            var typeface =
                new Typeface(indicator.FontFamily, indicator.FontStyle, indicator.FontWeight, indicator.FontStretch);
            var text =
                new FormattedText(
                    indicator.Text ?? string.Empty,
                    CultureInfo.CurrentUICulture,
                    indicator.FlowDirection,
                    typeface,
                    indicator.FontSize,
                    indicator.Foreground ?? Brushes.Transparent,
                    VisualTreeHelper.GetDpi(indicator).PixelsPerDip);
            return Math.Max(
                DevicePixelExtent(indicator.DesiredSize.Width, indicator),
                DevicePixelExtent(
                    text.WidthIncludingTrailingWhitespace + indicator.Margin.Left + indicator.Margin.Right,
                    indicator));
        }

        private static double DevicePixelExtent(double width, UIElement visual)
        {
            if (width <= 0 || visual.Visibility == Visibility.Collapsed)
            {
                return 0;
            }
            double scale = VisualTreeHelper.GetDpi(visual).DpiScaleX;
            return (Math.Floor(width * scale) + 1) / scale;
        }
    }
}
