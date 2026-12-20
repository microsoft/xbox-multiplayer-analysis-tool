// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;

namespace XMAT.WebServiceCapture.Proxy
{
    internal static class HttpContentRules
    {
        internal static bool StatusForbidsContent(int status) => status is 204 or 205 or 304;

        internal static bool ResponseMayCarryContent(string method, int status) =>
            !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase) &&
            status >= 200 &&
            !StatusForbidsContent(status);
    }
}
