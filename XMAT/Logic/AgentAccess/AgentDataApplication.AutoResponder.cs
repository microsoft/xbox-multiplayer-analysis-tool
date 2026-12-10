// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.AgentAccess
{
    internal sealed record AgentPreviewRule(string Pattern, string Method, int Status,
        AutoResponderMatchMode MatchMode = AutoResponderMatchMode.LegacyGlob, bool Enabled = true,
        AutoResponderAction Action = AutoResponderAction.Respond);

    internal sealed partial class AgentDataApplication
    {
        internal JsonElement PreviewAutoResponder(AgentSession session, AgentPreviewRule[] rules, string url, string method,
            Guid? resultId, int? rowOffset, bool localNotFound, CancellationToken token)
        {
            DemandAccepting();
            var permission = new AgentPermission(AgentCapability.SummaryRead, AgentScope.Application);
            Entry entry = resultId.HasValue ? GetEntry(session, resultId.Value) : null;
            if (entry == null) Runtime.Demand(session, permission);
            using var lease = entry == null ? null : Use(entry, false);
            token.ThrowIfCancellationRequested();
            if (rules == null || (entry != null) != rowOffset.HasValue ||
                (entry != null && (url != null || method != null || entry.Result.Kind != CaptureDataKind.WebProxy)))
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            if (rules.Length > 32 || url?.Length > 4096 || method?.Length > 64)
                throw new AgentAccessException(AgentAccessError.LimitExceeded);

            Uri target = null;
            if (entry != null)
            {
                var index = rowOffset.Value;
                if (index < 0 || index >= entry.Result.Records.Count)
                    throw new AgentAccessException(AgentAccessError.OperationNotFound);
                var row = entry.Result.Records[index];
                // Never fetch raw detail to resolve a projected summary.
                method = row.MetadataTruncated ? null : row.Method;
                if (method != null && Runtime.DataPolicy.Redacts && Runtime.DataPolicy.Text(method, token) != method)
                    method = null;
            }
            else if (!RequestReplayDraft.IsValidMethod(method) || method == "*" || !RequestReplayDraft.IsValidRequestFileUrl(url) ||
                url.Contains('#') || !Uri.TryCreate(url, UriKind.Absolute, out target))
                throw new AgentAccessException(AgentAccessError.InvalidRequest);

            var drafts = new AutoResponderRule[rules.Length];
            try
            {
                for (int index = 0; index < rules.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var draft = rules[index];
                    if (draft == null || draft.Method?.Length > 64)
                        throw new AgentAccessException(AgentAccessError.InvalidRequest);
                    drafts[index] = new AutoResponderRule(draft.Pattern, draft.Method, draft.Status, "", "", 0,
                        matchMode: draft.MatchMode, enabled: draft.Enabled, action: draft.Action);
                }
            }
            catch (ArgumentException) { throw new AgentAccessException(AgentAccessError.InvalidRequest); }
            catch (NotSupportedException) { throw new AgentAccessException(AgentAccessError.InvalidRequest); }

            AutoResponderDecision decision = new(null, localNotFound);
            bool insufficient = target == null && drafts.Any(rule => rule.CouldMatchMethod(method));
            if (target != null)
            {
                var preview = new AutoResponderRules();
                preview.ApplyImport(new(drafts, localNotFound));
                decision = preview.Evaluate(method, target);
            }
            token.ThrowIfCancellationRequested();
            if (entry == null) Runtime.Demand(session, permission);
            else GetEntry(session, resultId.Value);
            DemandAccepting();
            return AgentJson.Encode(new
            {
                verdict = insufficient ? "insufficientProjectedData" : decision.Rule != null ? "matched" : "unmatched",
                decision.MatchedRuleIndex,
                responseStatus = insufficient ? null : decision.Status,
                action = insufficient ? null : decision.Rule?.Action.ToString().ToLowerInvariant() ??
                    (decision.LocalMiss ? "local404" : "passthrough"),
            });
        }
    }
}
