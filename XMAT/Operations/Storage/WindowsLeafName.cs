// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;

namespace XMAT.Operations.Storage
{
    internal static class WindowsLeafName
    {
        private static readonly SearchValues<char> InvalidChars = SearchValues.Create("\"*/:<>?\\|");

        internal static bool IsValid(ReadOnlySpan<char> name)
        {
            if (name.IsEmpty || name[^1] is '.' or ' ' || name.ContainsAny(InvalidChars) ||
                name.ContainsAnyInRange('\0', '\u001f') || name.ContainsAnyInRange('\u007f', '\u009f') ||
                HasLoneSurrogate(name))
            {
                return false;
            }

            int dot = name.IndexOf('.');
            ReadOnlySpan<char> stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
            return !IsDeviceName(stem);
        }

        private static bool IsDeviceName(ReadOnlySpan<char> stem) =>
            stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 &&
                (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                "123456789\u00b9\u00b2\u00b3".Contains(stem[3]));

        private static bool HasLoneSurrogate(ReadOnlySpan<char> name)
        {
            for (int index = 0; index < name.Length; index++)
            {
                if (char.IsHighSurrogate(name[index]) && index + 1 < name.Length &&
                    char.IsLowSurrogate(name[index + 1]))
                {
                    index++;
                }
                else if (char.IsSurrogate(name[index]))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
