// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Windows.Data;

namespace XMAT
{
    // Shows text written in capitals, such as "STATUS", in title case ("Status"). Text that already has lower-case
    // letters is shown as it is. XMAT's text is English, so it's cased the same in every culture: a culture such as
    // Turkish would lower an I to a dotless ı.
    public sealed class TitleCaseConverter : IValueConverter
    {
        // VALUE in title case, as the converter shows it, or null when it isn't text.
        internal static string TitleCase(object value) =>
            new TitleCaseConverter().Convert(value, typeof(string), null, CultureInfo.InvariantCulture) as string;

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string text || text.Any(char.IsLower))
            {
                return value;
            }

            TextInfo english = CultureInfo.InvariantCulture.TextInfo;
            return english.ToTitleCase(english.ToLower(text));
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
