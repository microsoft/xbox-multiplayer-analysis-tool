// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.ApplicationServices;

namespace XMAT
{
    internal static class ConsoleAddress
    {
        internal static bool IsValid(string text) => CaptureDevices.IsValidConsoleAddress(text);
    }
}
