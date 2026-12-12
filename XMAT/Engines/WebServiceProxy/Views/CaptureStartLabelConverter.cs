// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Windows.Data;

namespace XMAT.WebServiceCapture
{
    // Start label also reflects armed breakpoints and the running Stop state.
    internal sealed class CaptureStartLabelConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values is { Length: > 0 } && values[0] is true ? CaptureConnectionView.StopTraceText
            : values is { Length: > 1 } && values[1] is true ? CaptureConnectionView.StartWithBreakpointsText
            : CaptureConnectionView.StartTraceText;

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
