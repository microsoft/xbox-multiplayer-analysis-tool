// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT.Operations.Replay
{
    // Why an <@INCLUDE@> template was not resolved: stable, data-free codes that the composer, xmat and
    // xmat_preview_replay share.
    internal static class IncludeCodes
    {
        internal const string InvalidText = "replay.include.invalid-text";
        internal const string Malformed = "replay.include.malformed";
        internal const string NoTokens = "replay.include.no-tokens";
        internal const string TooMany = "replay.include.too-many";
        internal const string Unauthorized = "replay.include.unauthorized";
        internal const string TooLarge = "replay.include.too-large";
        internal const string NotFound = "replay.include.not-found";
        internal const string UnsupportedFile = "replay.include.unsupported-file";
        internal const string Unreadable = "replay.include.unreadable";
    }
}
