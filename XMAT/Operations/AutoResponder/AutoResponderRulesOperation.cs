// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Operations.AutoResponder
{
    internal sealed record AutoResponderRulesRequest(string FilePath, Uri TestUrl = null, string Method = null, string SazPath = null,
        AutoResponderRuleSet Rules = null);

    internal sealed record AutoResponderMatchResult(
        int? MatchedRuleIndex, int? ResponseStatus, string Action = null, string Verdict = null);
    internal sealed record AutoResponderRulesResult(int RuleCount, int? MatchedRuleIndex, int? ResponseStatus,
        IReadOnlyList<AutoResponderMatchResult> Sessions = null, string Action = null, string Verdict = null);

    // Offline only: never enables rules or sends requests.
    internal sealed class AutoResponderRulesOperation :
        IOperation<AutoResponderRulesRequest, AutoResponderRulesResult>
    {
        public async Task<OperationResult<AutoResponderRulesResult>> ExecuteAsync(
            AutoResponderRulesRequest request,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            if (request == null || (request.FilePath == null) == (request.Rules == null) ||
                (request.FilePath != null && string.IsNullOrWhiteSpace(request.FilePath)) ||
                (request.Rules != null && (request.TestUrl == null || request.SazPath != null)) ||
                (request.TestUrl == null) != (request.Method == null) ||
                (request.SazPath != null && (string.IsNullOrWhiteSpace(request.SazPath) || request.TestUrl != null)) ||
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
                loaded = request.Rules != null
                    ? OperationResult<AutoResponderRuleSet>.Success(request.Rules)
                    : await Task.Run(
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

                AutoResponderMatchResult Match(string method, Uri url) =>
                    staged.HasEnabledUnresolved
                        ? new(null, null, null, "indeterminate")
                        : Describe(rules.Evaluate(method, url));

                if (request.SazPath != null)
                {
                    var frames = await Task.Run(() => AutoResponderLocalInput.ReadArchive(request.SazPath, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    var sessions = new List<AutoResponderMatchResult>(frames.Records.Count);
                    foreach (var frame in frames.Records)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string target = RequestReplayDraft.CaptureUrl(frame);
                        if (string.IsNullOrWhiteSpace(frame.Method) || frame.Method.Length > 128 ||
                            !RequestReplayDraft.IsValidRequestFileUrl(target) ||
                            !Uri.TryCreate(target, UriKind.Absolute, out var uri) || !IsValidTestTarget(uri, frame.Method))
                            return InvalidArchive();
                        sessions.Add(Match(frame.Method, uri));
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    return OperationResult<AutoResponderRulesResult>.Success(new(staged.Rules.Count, null, null, sessions.AsReadOnly()));
                }

                var match = request.TestUrl == null ? null : Match(request.Method, request.TestUrl);
                return OperationResult<AutoResponderRulesResult>.Success(
                    new AutoResponderRulesResult(
                        staged.Rules.Count, match?.MatchedRuleIndex, match?.ResponseStatus,
                        Action: match?.Action, Verdict: match?.Verdict));
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    "autoresponder.cancelled",
                    "AutoResponder validation was cancelled.");
            }
            catch (Exception ex) when (request.SazPath != null && ex is (IOException or BoundedSazException or InvalidDataException or
                ArgumentException or FormatException or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException))
            {
                return InvalidArchive();
            }
            catch (ArgumentException)
            {
                return Failure(
                    OperationOutcome.InvalidInput,
                    "autoresponder.rules.invalid",
                    "The AutoResponder rule file is invalid.");
            }
        }

        private static OperationResult<AutoResponderRulesResult> InvalidArchive() =>
            Failure(OperationOutcome.InvalidInput, "autoresponder.test.archive-invalid",
                "The local archive could not be tested in full. Check its format, request targets and size limits.");

        // Shared first-match preview evaluates as if AutoResponder were enabled.
        internal static AutoResponderMatchResult Test(AutoResponderRuleSet rules, string method, Uri url)
        {
            if (rules.HasEnabledUnresolved)
                return new(null, null, null, "indeterminate");
            var evaluator = new AutoResponderRules();
            evaluator.ApplyImport(rules);
            return Describe(evaluator.Evaluate(method, url));
        }

        internal static AutoResponderMatchResult Describe(AutoResponderDecision decision)
        {
            int? index = decision.MatchedRuleIndex;
            string action = decision.Rule?.Action.ToString().ToLowerInvariant() ??
                (decision.LocalMiss ? "local404" : "passthrough");
            return new(index, decision.Status, action,
                index != null ? "matched" : "unmatched");
        }

        private static bool IsValidTestTarget(Uri url, string method) =>
            url.IsAbsoluteUri &&
            (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(url.Host) &&
            string.IsNullOrEmpty(url.UserInfo) &&
            string.IsNullOrEmpty(url.Fragment) &&
            !url.OriginalString.Contains('#') &&
            IsValidTestMethod(method);

        internal static bool IsValidTestMethod(string method) =>
            RequestReplayDraft.IsValidMethod(method) && method != "*" &&
            !method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase);

        private static OperationResult<AutoResponderRulesResult> Failure(
            OperationOutcome outcome,
            string code,
            string message) =>
            OperationResult<AutoResponderRulesResult>.Failure(
                outcome,
                new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}
