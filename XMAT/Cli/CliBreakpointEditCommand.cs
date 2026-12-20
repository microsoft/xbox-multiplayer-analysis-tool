// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using XMAT.Operations;
using XMAT.Operations.Captures;

namespace XMAT.Cli
{
    internal sealed record CliBreakpointEditCommand(
        Guid PauseId,
        long Revision,
        string PatchPath,
        BreakpointEditConsent Consent)
    {
        internal const string InvalidCode = "capture.breakpoint.edit.command-invalid";

        internal static OperationResult<CliBreakpointEditCommand> Parse(string command)
        {
            ArgumentNullException.ThrowIfNull(command);
            IReadOnlyList<string> words = Tokenize(command);
            if (words == null || words.Count < 4 || words[0] != "edit" ||
                !Guid.TryParseExact(words[1], "N", out Guid pauseId) || pauseId == Guid.Empty ||
                !long.TryParse(words[2], NumberStyles.None, CultureInfo.InvariantCulture, out long revision) ||
                revision <= 0)
            {
                return Invalid();
            }

            BreakpointEditConsent consent = BreakpointEditConsent.None;
            for (int index = 4; index < words.Count; index++)
            {
                BreakpointEditConsent requested = words[index] switch
                {
                    "--allow-method-change" => BreakpointEditConsent.MethodChange,
                    "--allow-origin-change" => BreakpointEditConsent.OriginChange,
                    _ => BreakpointEditConsent.None,
                };
                if (requested == BreakpointEditConsent.None || (consent & requested) != 0)
                {
                    return Invalid();
                }
                consent |= requested;
            }
            return OperationResult<CliBreakpointEditCommand>.Success(
                new(pauseId, revision, words[3], consent));
        }

        private static OperationResult<CliBreakpointEditCommand> Invalid() =>
            OperationResult<CliBreakpointEditCommand>.Failure(
                OperationOutcome.InvalidInput,
                [
                    new(
                        InvalidCode,
                        OperationDiagnosticSeverity.Error,
                        "Use edit ID REVISION PATCH_FILE with optional explicit method or origin consent flags."),
                ]);

        private static IReadOnlyList<string> Tokenize(string command)
        {
            var words = new List<string>();
            var current = new StringBuilder();
            bool quoted = false;
            for (int index = 0; index < command.Length; index++)
            {
                char value = command[index];
                if (value == '"')
                {
                    quoted = !quoted;
                    continue;
                }
                if (char.IsWhiteSpace(value) && !quoted)
                {
                    if (current.Length != 0)
                    {
                        words.Add(current.ToString());
                        current.Clear();
                    }
                    continue;
                }
                current.Append(value);
            }
            if (quoted)
            {
                return null;
            }
            if (current.Length != 0)
            {
                words.Add(current.ToString());
            }
            return words;
        }
    }
}
