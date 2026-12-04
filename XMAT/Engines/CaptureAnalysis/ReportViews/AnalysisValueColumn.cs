// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace XMAT.XboxLiveCaptureAnalysis
{
    // What a value in an analysis rule's data measures, which sets how the new look shows it.
    public enum AnalysisValueUnit
    {
        // A number of things, such as calls: whole, with digit grouping.
        Count,

        // Calls per second, to three significant digits.
        CallsPerSecond,

        // A time in milliseconds, whole.
        Milliseconds,

        // A share written as a fraction, such as 0.25, shown as a percentage to three significant digits.
        Share,
    }

    // The text of an analysis rule's value. The analysis writes its values as text in full, such as 0.04574146921599122;
    // the new look shows them rounded, with their unit. A value that isn't 0 never shows as 0.
    internal static class AnalysisValueFormat
    {
        // The text for RAW, a value as the analysis wrote it, and in FULL the whole value when the text rounds it, or null.
        // RAW is returned as it is when it isn't a finite number, such as "N/A".
        internal static string Text(string raw, AnalysisValueUnit unit, CultureInfo culture, out string full)
        {
            full = null;
            if (!TryParse(raw, culture, out double value))
            {
                return raw;
            }

            switch (unit)
            {
                case AnalysisValueUnit.CallsPerSecond:
                    string rate = Significant(value, culture);
                    if (!SameValue(rate, value, culture))
                    {
                        full = Localization.GetLocalizedString("ANALYSIS_VALUE_CALLS_PER_SECOND", value.ToString("R", culture));
                    }

                    return Localization.GetLocalizedString("ANALYSIS_VALUE_CALLS_PER_SECOND", rate);
                case AnalysisValueUnit.Milliseconds:
                    string time = Whole(value, culture);
                    if (!SameValue(time, value, culture))
                    {
                        full = Localization.GetLocalizedString("ANALYSIS_VALUE_MILLISECONDS", value.ToString("R", culture));
                    }

                    return Localization.GetLocalizedString("ANALYSIS_VALUE_MILLISECONDS", time);
                case AnalysisValueUnit.Share:
                    // The percentage to 15 digits, which hides the error of multiplying the fraction by 100.
                    double percent = double.Parse((value * 100).ToString("G15", culture), NumberStyles.Float, culture);
                    string share = Significant(percent, culture);
                    if (!SameValue(share, percent, culture))
                    {
                        full = Localization.GetLocalizedString("COLUMN_SUMMARY_PERCENT", percent.ToString("R", culture));
                    }

                    return Localization.GetLocalizedString("COLUMN_SUMMARY_PERCENT", share);
                default:
                    string count = Whole(value, culture);
                    if (!SameValue(count, value, culture))
                    {
                        full = raw;
                    }

                    return count;
            }
        }

        // VALUE to three significant digits, and whole from 100 on, with digit grouping: 0.000457, 0.0457, 4.57, 45.7,
        // 457, 4,570. A value too small for 15 decimals shows in scientific notation, such as 4.57E-16.
        private static string Significant(double value, CultureInfo culture)
        {
            double size = Math.Abs(value);
            if (size == 0 || size >= 100)
            {
                return value.ToString("N0", culture);
            }

            int decimals = 2 - (int)Math.Floor(Math.Log10(size));
            return decimals > 15 ? value.ToString("G3", culture) : value.ToString("#,0." + new string('#', decimals), culture);
        }

        // VALUE whole, with digit grouping, or to three significant digits when it isn't 0 but rounds to 0.
        private static string Whole(double value, CultureInfo culture)
        {
            double whole = Math.Round(value);
            return whole == 0 && value != 0 ? Significant(value, culture) : whole.ToString("N0", culture);
        }

        private static bool SameValue(string text, double value, CultureInfo culture) =>
            double.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, culture, out double shown) && shown == value;

        private static bool TryParse(string raw, CultureInfo culture, out double value) =>
            (double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, culture, out value) ||
                double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value)) &&
            double.IsFinite(value);
    }

    // A column of an analysis rule's data that shows a value at Path, which the analysis wrote as text, in its Unit. The
    // new look shows the value rounded, with its unit, and the whole value in the cell's tooltip when it rounds it; the
    // original look shows the text as the analysis wrote it. Both follow LookState. Copying a cell copies the whole value.
    public sealed class AnalysisValueColumn : DataGridTextColumn
    {
        private string _path;

        public AnalysisValueUnit Unit { get; set; }

        public string Path
        {
            get => _path;
            set
            {
                _path = value;
                Binding = Shown(new ValueConverter(this, tooltip: false));
                ClipboardContentBinding = new Binding(value) { Mode = BindingMode.OneWay };
                SortMemberPath = value;
            }
        }

        protected override FrameworkElement GenerateElement(DataGridCell cell, object dataItem)
        {
            FrameworkElement element = base.GenerateElement(cell, dataItem);
            BindingOperations.SetBinding(element, FrameworkElement.ToolTipProperty, Shown(new ValueConverter(this, tooltip: true)));
            return element;
        }

        // The value at Path, and the look.
        private MultiBinding Shown(IMultiValueConverter converter)
        {
            var binding = new MultiBinding { Converter = converter, Mode = BindingMode.OneWay };
            binding.Bindings.Add(new Binding(_path) { Mode = BindingMode.OneWay });
            binding.Bindings.Add(new Binding(nameof(LookState.IsNewLook)) { Source = LookState.Current, Mode = BindingMode.OneWay });
            return binding;
        }

        // A cell's text, or its tooltip: the whole value, in the new look when the text rounds it.
        private sealed class ValueConverter : IMultiValueConverter
        {
            private readonly AnalysisValueColumn _column;
            private readonly bool _tooltip;

            internal ValueConverter(AnalysisValueColumn column, bool tooltip)
            {
                _column = column;
                _tooltip = tooltip;
            }

            public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
            {
                string raw = values[0] as string;
                if (values[1] is not true || raw == null)
                {
                    return _tooltip ? null : raw;
                }

                string text = AnalysisValueFormat.Text(raw, _column.Unit, CultureInfo.CurrentCulture, out string full);
                return _tooltip ? full : text;
            }

            public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
                throw new NotSupportedException();
        }
    }
}
