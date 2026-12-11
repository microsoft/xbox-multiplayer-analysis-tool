// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Operations.AutoResponder
{
    // SkipIneligible selects omission versus all-or-none conversion.
    internal sealed record AutoResponderSessionRulesRequest(
        IReadOnlyList<ProxyConnectionModel> Sessions, bool SkipIneligible = false);

    internal sealed record AutoResponderSessionRulesResult(IReadOnlyList<AutoResponderRule> Drafts, int Skipped);

    // Produces disabled exact-response drafts without changing rules or sending.
    internal sealed class AutoResponderSessionRulesOperation :
        IOperation<AutoResponderSessionRulesRequest, AutoResponderSessionRulesResult>
    {
        internal const int MaximumSessions = 128;

        public Task<OperationResult<AutoResponderSessionRulesResult>> ExecuteAsync(
            AutoResponderSessionRulesRequest request, OperationContext context, CancellationToken cancellationToken) =>
            Task.Run(() => CreateDrafts(request, cancellationToken), CancellationToken.None);

        internal static OperationResult<AutoResponderSessionRulesResult> CreateDrafts(
            AutoResponderSessionRulesRequest request, CancellationToken cancellationToken)
        {
            if (request?.Sessions == null || request.Sessions.Count == 0 || request.Sessions.Count > MaximumSessions)
                return Failure(OperationOutcome.InvalidInput, "autoresponder.sessions.invalid",
                    "Choose from 1 to 128 captured sessions.");

            var drafts = new List<AutoResponderRule>(request.Sessions.Count);
            int skipped = 0;
            foreach (ProxyConnectionModel session in request.Sessions)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Failure(OperationOutcome.Cancelled, "autoresponder.cancelled", "AutoResponder import was cancelled.");
                if (AutoResponderRule.TryCreateFromCapturedResponse(session, out AutoResponderRule draft, out _))
                    drafts.Add(draft);
                else if (request.SkipIneligible)
                    skipped++;
                else
                    return Failure(OperationOutcome.InvalidInput, "autoresponder.sessions.ineligible",
                        "A session has no complete response of at most 1 MiB that can be replayed as a rule.");
            }

            return OperationResult<AutoResponderSessionRulesResult>.Success(new(drafts.AsReadOnly(), skipped));
        }

        private static OperationResult<AutoResponderSessionRulesResult> Failure(
            OperationOutcome outcome, string code, string message) =>
            OperationResult<AutoResponderSessionRulesResult>.Failure(
                outcome, new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}
