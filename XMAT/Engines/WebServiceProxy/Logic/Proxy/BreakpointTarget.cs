// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture.Proxy
{
    // What a breakpoint pauses: one exact HTTP(S) URL on a loopback IP address, without a query, at one stage. The
    // terminal, the desktop's configuration and the coordinator all validate through here, so each holds the same
    // canonical URL.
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
                : throw new ArgumentException("Use an exact loopback IP URL without a query.", parameterName);
    }
}
