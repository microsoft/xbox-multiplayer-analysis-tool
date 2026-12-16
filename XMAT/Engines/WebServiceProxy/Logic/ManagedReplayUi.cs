// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture
{
    // Shared GUI wording decisions for typed managed-route outcomes. HTTP status alone never selects these words.
    internal static class ManagedReplayUi
    {
        internal static string OwnerCancellationText(int recorded, long planned, string destination) =>
            Localization.GetLocalizedString(
                "REPLAY_CANCELLED_BY_OWNER",
                recorded,
                planned,
                destination);

        internal static string RefusalKey(string code, string prefix, string unknownKey)
        {
            if (!ManagedReplayRefusals.TryParse(code, out ManagedReplayRefusal refusal))
            {
                return unknownKey;
            }

            return prefix + (refusal switch
            {
                ManagedReplayRefusal.Unsupported => "UNSUPPORTED",
                ManagedReplayRefusal.OutOfScope => "SCOPE",
                ManagedReplayRefusal.Changed => "CHANGED",
                ManagedReplayRefusal.Loop => "LOOP",
                ManagedReplayRefusal.Rejected => "REJECTED",
                _ => "UNKNOWN",
            });
        }
    }
}
