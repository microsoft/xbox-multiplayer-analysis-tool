// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.ApplicationServices;

namespace XMAT
{
    // Whether text names a console that New Capture can add: an IPv4 address, or a hostname.
    internal static class ConsoleAddress
    {
        internal static bool IsValid(string text) => CaptureDevices.IsValidConsoleAddress(text);
    }
}
