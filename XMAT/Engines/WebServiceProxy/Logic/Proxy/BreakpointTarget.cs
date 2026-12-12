// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture.Proxy
{
    // Canonical exact loopback HTTP(S) target and stage, without credentials, query, or fragment.
    internal sealed record BreakpointTarget
    {
        private BreakpointTarget(string url, BreakpointStage stage)
        {
            Url = url;
            Stage = stage;
        }

        internal string Url { get; }
        internal BreakpointStage Stage { get; }

        internal static bool TryCreate(string url, BreakpointStage stage, out BreakpointTarget target)
        {
            target = null;
            if (!Enum.IsDefined(stage))
            {
                return false;
            }
            AutoResponderMatcher matcher;
            try
            {
                matcher = new AutoResponderMatcher(url, "*", AutoResponderMatchMode.Exact);
            }
            catch (ArgumentException)
            {
                return false;
            }
            var uri = new Uri(matcher.Pattern);
            if (!IPAddress.TryParse(uri.IdnHost, out IPAddress address) || !IPAddress.IsLoopback(address) ||
                !string.IsNullOrEmpty(uri.Query))
            {
                return false;
            }
            target = new(matcher.Pattern, stage);
            return true;
        }

        internal static BreakpointTarget Create(string url, BreakpointStage stage, string parameterName) =>
            TryCreate(url, stage, out BreakpointTarget target)
                ? target
                : throw new ArgumentException(
                    "Use an exact loopback IP URL without credentials, a query or a fragment.", parameterName);
    }
}
