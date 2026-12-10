// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Operations.AutoResponder
{
    internal sealed record AutoResponderRulesRequest(string FilePath, Uri TestUrl = null, string Method = null);

    internal sealed record AutoResponderRulesResult(int RuleCount, int? MatchedRuleIndex, int? ResponseStatus);

    // Offline only: never enables rules or sends requests.
    internal sealed class AutoResponderRulesOperation :
        IOperation<AutoResponderRulesRequest, AutoResponderRulesResult>
    {
        public async Task<OperationResult<AutoResponderRulesResult>> ExecuteAsync(
            AutoResponderRulesRequest request,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.FilePath) ||
                (request.TestUrl == null) != (request.Method == null) ||
                (request.TestUrl != null && !IsValidTestTarget(request.TestUrl, request.Method)))
            {
                return Failure(
                    OperationOutcome.InvalidInput,
                    "autoresponder.options.invalid",
                    "AutoResponder options are invalid.");
            }

            OperationResult<AutoResponderRuleSet> loaded;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                loaded = await Task.Run(
                    () => AutoResponderRuleFileReader.Read(request.FilePath, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    "autoresponder.cancelled",
                    "AutoResponder validation was cancelled.");
            }

            if (!loaded.Succeeded)
            {
                return new OperationResult<AutoResponderRulesResult>(
                    loaded.Outcome,
                    null,
                    loaded.Diagnostics);
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                AutoResponderRules rules = new();
                AutoResponderRuleSet staged = loaded.Value;
                rules.ApplyImport(staged);
                cancellationToken.ThrowIfCancellationRequested();

                AutoResponderDecision decision = request.TestUrl == null ? default : rules.Evaluate(request.Method, request.TestUrl);
                AutoResponderRule match = decision.Rule;
                int? matchIndex = null;
                if (match != null)
                {
                    for (int index = 0; index < staged.Rules.Count; index++)
                    {
                        if (staged.Rules[index].Id == match.Id)
                        {
                            matchIndex = index + 1;
                            break;
                        }
                    }
                }

                return OperationResult<AutoResponderRulesResult>.Success(
                    new AutoResponderRulesResult(staged.Rules.Count, matchIndex, decision.Status));
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    "autoresponder.cancelled",
                    "AutoResponder validation was cancelled.");
            }
            catch (ArgumentException)
            {
                return Failure(
                    OperationOutcome.InvalidInput,
                    "autoresponder.rules.invalid",
                    "The AutoResponder rule file is invalid.");
            }
        }

        private static bool IsValidTestTarget(Uri url, string method) =>
            url.IsAbsoluteUri &&
            (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(url.Host) &&
            string.IsNullOrEmpty(url.UserInfo) &&
            string.IsNullOrEmpty(url.Fragment) &&
            !url.OriginalString.Contains('#') &&
            RequestReplayDraft.IsValidMethod(method);

        private static OperationResult<AutoResponderRulesResult> Failure(
            OperationOutcome outcome,
            string code,
            string message) =>
            OperationResult<AutoResponderRulesResult>.Failure(
                outcome,
                new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}
