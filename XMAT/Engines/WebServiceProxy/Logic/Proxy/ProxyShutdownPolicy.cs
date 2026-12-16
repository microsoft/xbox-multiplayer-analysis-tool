// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;

namespace XMAT.WebServiceCapture.Proxy
{
    internal static class ProxyShutdownPolicy
    {
        // Shared stop budget; capture callback draining is separate.
        internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

        // Final grace period for streamed-response recording after the shared budget expires.
        internal static readonly TimeSpan FinalizationGrace = TimeSpan.FromSeconds(1);
    }
}
