// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Data;
using XMAT.NetworkTrace.Models;

namespace XMAT.NetworkTrace
{
    // A packet's bytes in hex, then, after a blank line, the bytes read as UTF-8 text. As a multi-value converter, its
    // second value is LookState.IsNewLook: the new look writes the hex in rows of 16 bytes, as hex dumps do, and the
    // original look runs the bytes on in one line that wraps.
    internal class NetworkPayloadConverter : IValueConverter, IMultiValueConverter
    {
        internal const int BytesPerRow = 16;

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Format(value, rows: false);

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            Format(values?.Length > 0 ? values[0] : null, rows: values?.Length > 1 && values[1] is true);

        private static string Format(object value, bool rows)
        {
            if (value == null || value == DependencyProperty.UnsetValue)
            {
                return string.Empty;
            }

            if (value is not NetworkTracePacketDataModel model)
            {
                throw new ArgumentException("NetworkPayloadConverter received a value that wasn't a NetworkTracePacketDataModel");
            }

            var sb = new StringBuilder();
            byte[] payload = model.Payload;
            for (int index = 0; index < payload.Length; index++)
            {
                if (rows && index > 0)
                {
                    sb.Append(index % BytesPerRow == 0 ? '\n' : ' ');
                }

                sb.Append($"{payload[index]:X02}");
                if (!rows)
                {
                    sb.Append(' ');
                }
            }

            sb.Append("\n\n");
            sb.Append(Encoding.UTF8.GetString(payload));

            return sb.ToString();
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException("NetworkTracePacketDataModel.ConvertBack() not implemented");
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException("NetworkTracePacketDataModel.ConvertBack() not implemented");
        }
    }
}
