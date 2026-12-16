// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using XMAT.Operations;
using XMAT.Operations.AutoResponder;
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
            AutoResponderRuleSet set = CreateRules(rules, localNotFound, token);
            return PreviewAutoResponder(session, set, url, method, resultId, rowOffset,
                summary: null, additionalPermission: null, token: token);
        }

        internal async Task<JsonElement> PreviewAutoResponderAsync(
            AgentSession session,
            AgentPreviewRule[] rules,
            Guid? farxInputId,
            long? farxInputLength,
            string farxInputSha256,
            string url,
            string method,
            Guid? resultId,
            int? rowOffset,
            bool localNotFound,
            CancellationToken token)
        {
            DemandAccepting();
            var permission = new AgentPermission(AgentCapability.SummaryRead, AgentScope.Application);
            bool farx = farxInputId.HasValue || farxInputLength.HasValue || farxInputSha256 != null;
            if (farx)
            {
                if (rules != null || farxInputId is not Guid inputId ||
                    farxInputLength is not long inputLength ||
                    string.IsNullOrEmpty(farxInputSha256) || localNotFound)
                    throw new AgentAccessException(AgentAccessError.InvalidRequest);
                if (url?.Length > 4096 || method?.Length > 64)
                    throw new AgentAccessException(AgentAccessError.LimitExceeded);
                if (Inputs == null)
                    throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
                var filePermission = new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(inputId));
                Runtime.Demand(session, new[] { permission, filePermission });
                InputFileDescriptor descriptor = ExactInput(
                    inputId, inputLength, farxInputSha256, CaptureInputKind.AutoResponderFarx);
                AgentLimits limits = Runtime.GetResponseLimits(session);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
                AutoResponderFarxImportResult imported;
                try
                {
                    imported = await Inputs.ReadAutoResponderRuleFileAsync(
                        descriptor.Id, CaptureInputKind.AutoResponderFarx, AutoResponderFarxReader.MaximumFileBytes,
                        (admitted, stream, cancellationToken) =>
                        {
                            DemandExactInput(admitted, descriptor);
                            Runtime.Demand(session, new[] { permission, filePermission });
                            return Task.FromResult(AutoResponderFarxOperation.Import(stream, cancellationToken));
                        }, deadline.Token);
                }
                catch (CaptureFileException exception)
                {
                    throw AgentFileErrors.Translate(exception);
                }
                catch (Exception exception) when (exception is XmlException or ArgumentException or FormatException or NotSupportedException)
                {
                    throw new AgentAccessException(AgentAccessError.InvalidRequest);
                }
                catch (IOException)
                {
                    throw new AgentAccessException(AgentAccessError.ExecutionFailed);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new AgentAccessException(AgentAccessError.QueryTimeout);
                }
                DemandAccepting();
                Runtime.Demand(session, new[] { permission, filePermission });
                var summary = AutoResponderFarxOperation.Summary(
                    imported.Entries, imported.Indeterminate, published: false);
                return PreviewAutoResponder(
                    session, imported.Rules, url, method, resultId, rowOffset, summary, filePermission, token);
            }
            if (url?.Length > 4096 || method?.Length > 64)
                throw new AgentAccessException(AgentAccessError.LimitExceeded);
            return PreviewAutoResponder(session, CreateRules(rules, localNotFound, token),
                url, method, resultId, rowOffset,
                summary: null, additionalPermission: null, token: token);
        }

        internal async Task<JsonElement> PreviewAutoResponderPathAsync(
            AgentSession session,
            AgentPreviewRule[] rules,
            string farxPath,
            string url,
            string method,
            Guid? resultId,
            int? rowOffset,
            bool localNotFound,
            CancellationToken cancellationToken)
        {
            if (farxPath == null)
                return await PreviewAutoResponderAsync(
                    session, rules, null, null, null, url, method, resultId, rowOffset,
                    localNotFound, cancellationToken);
            if (rules != null || localNotFound)
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            InputFileDescriptor input = await AgentLocalFileRequests.InputAsync(
                Runtime, session, Inputs, farxPath, CaptureInputKind.AutoResponderFarx,
                AutoResponderFarxReader.MaximumFileBytes, cancellationToken);
            return await PreviewAutoResponderAsync(
                session, null, input.Id, input.Length, input.Sha256, url, method, resultId, rowOffset,
                localNotFound: false, token: cancellationToken);
        }

        private JsonElement PreviewAutoResponder(
            AgentSession session,
            AutoResponderRuleSet ruleSet,
            string url,
            string method,
            Guid? resultId,
            int? rowOffset,
            AutoResponderFarxSummary summary,
            AgentPermission additionalPermission,
            CancellationToken token)
        {
            DemandAccepting();
            var permission = new AgentPermission(AgentCapability.SummaryRead, AgentScope.Application);
            Entry entry = resultId.HasValue ? GetEntry(session, resultId.Value) : null;
            if (entry == null)
                Runtime.Demand(session, additionalPermission == null
                    ? [permission]
                    : [permission, additionalPermission]);
            else if (additionalPermission != null)
                Runtime.Demand(session, additionalPermission);
            using var lease = entry == null ? null : Use(entry, false);
            token.ThrowIfCancellationRequested();
            if (ruleSet == null || (entry != null) != rowOffset.HasValue ||
                (entry != null && (url != null || method != null || entry.Result.Kind != CaptureDataKind.WebProxy)))
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            if (url?.Length > 4096 || method?.Length > 64)
                throw new AgentAccessException(AgentAccessError.LimitExceeded);

            Uri target = null;
            if (entry != null)
            {
                if (rowOffset is not int index || index < 0 || index >= entry.Result.Records.Count)
                    throw new AgentAccessException(AgentAccessError.OperationNotFound);
                var row = entry.Result.Records[index];
                // Never fetch raw detail to resolve a projected summary.
                method = row.MetadataTruncated ? null : row.Method;
                if (method != null && Runtime.DataPolicy.Redacts && Runtime.DataPolicy.Text(method, token) != method)
                    method = null;
            }
            else if (!AutoResponderRulesOperation.IsValidTestMethod(method) || !RequestReplayDraft.IsValidRequestFileUrl(url) ||
                url.Contains('#') || !Uri.TryCreate(url, UriKind.Absolute, out target))
                throw new AgentAccessException(AgentAccessError.InvalidRequest);

            AutoResponderMatchResult match = target != null
                ? AutoResponderRulesOperation.Test(ruleSet, method, target)
                : ruleSet.HasEnabledUnresolved
                    ? new(null, null, null, "indeterminate")
                    : AutoResponderRulesOperation.Describe(new(null, ruleSet.LocalNotFound));
            // Without a projected URL, return unmatched only when neither a method rule
            // nor local-404 policy could apply.
            bool insufficient = target == null && !ruleSet.HasEnabledUnresolved &&
                (ruleSet.LocalNotFound || ruleSet.Rules.Any(rule => rule.CouldMatchMethod(method)));
            token.ThrowIfCancellationRequested();
            if (entry == null)
                Runtime.Demand(session, additionalPermission == null
                    ? [permission]
                    : [permission, additionalPermission]);
            else
            {
                GetEntry(session, resultId.Value);
                if (additionalPermission != null) Runtime.Demand(session, additionalPermission);
            }
            DemandAccepting();
            string verdict = ruleSet.HasEnabledUnresolved
                ? "indeterminate"
                : insufficient ? "insufficientProjectedData"
                : match.MatchedRuleIndex != null ? "matched" : "unmatched";
            int? matchedRuleIndex = verdict is "indeterminate" or "insufficientProjectedData"
                ? null
                : match.MatchedRuleIndex;
            int? responseStatus = verdict is "indeterminate" or "insufficientProjectedData"
                ? null
                : match.ResponseStatus;
            string action = verdict is "indeterminate" or "insufficientProjectedData" ? null : match.Action;
            if (summary == null)
            {
                return AgentJson.Encode(new { verdict, matchedRuleIndex, responseStatus, action });
            }
            return AgentJson.Encode(new
            {
                verdict,
                matchedRuleIndex,
                responseStatus,
                action,
                farx = new
                {
                    summary.EntryCount,
                    summary.Converted,
                    summary.Approximated,
                    summary.Unsupported,
                    summary.Indeterminate,
                    summary.Reasons,
                },
            });
        }

        private static AutoResponderRuleSet CreateRules(
            AgentPreviewRule[] rules, bool localNotFound, CancellationToken token)
        {
            if (rules == null)
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            if (rules.Length > 32)
                throw new AgentAccessException(AgentAccessError.LimitExceeded);
            var drafts = new AutoResponderRule[rules.Length];
            try
            {
                for (int index = 0; index < rules.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    AgentPreviewRule draft = rules[index];
                    if (draft == null || draft.Method?.Length > 64)
                        throw new AgentAccessException(AgentAccessError.InvalidRequest);
                    drafts[index] = new AutoResponderRule(draft.Pattern, draft.Method, draft.Status, "", "", 0,
                        matchMode: draft.MatchMode, enabled: draft.Enabled, action: draft.Action);
                }
            }
            catch (ArgumentException) { throw new AgentAccessException(AgentAccessError.InvalidRequest); }
            catch (NotSupportedException) { throw new AgentAccessException(AgentAccessError.InvalidRequest); }
            return new(drafts, localNotFound);
        }

        internal async Task<Guid> ExportAutoResponderFarxAsync(
            AgentSession session,
            Guid inputId,
            long inputLength,
            string inputSha256,
            Guid folderId,
            string fileName,
            string idempotencyKey,
            CancellationToken cancellationToken,
            string requestHash = null)
        {
            DemandAccepting();
            if (Inputs == null || FileExports == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            if (inputId == Guid.Empty || folderId == Guid.Empty || inputLength < 0 ||
                inputSha256?.Length != 64 || !inputSha256.All(Uri.IsHexDigit) ||
                string.IsNullOrWhiteSpace(fileName) || fileName.Length > 260)
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            var requirements = new[]
            {
                new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(inputId)),
                new AgentPermission(AgentCapability.FileWrite, AgentScope.ExportFolder(folderId)),
            };
            Runtime.Demand(session, requirements);
            string hash = requestHash ?? AgentOperationDescriptor.Hash(new
            {
                inputId,
                inputLength,
                inputSha256,
                folderId,
                fileName,
            });
            Guid? replay = Runtime.FindReplay(session, idempotencyKey, "autoresponder.export_farx", hash);
            if (replay.HasValue) return replay.Value;

            InputFileDescriptor input = ExactInput(
                inputId, inputLength, inputSha256, CaptureInputKind.AutoResponderRules);
            var destination = new CaptureLocalDestination(folderId, fileName, Overwrite: null);
            await ValidateFarxDestinationAsync(destination, cancellationToken);
            ExportFolderDescriptor folder = FileExports.GetFolders().SingleOrDefault(item => item.Id == folderId)
                ?? throw new AgentAccessException(AgentAccessError.InvalidRequest);
            AutoResponderFarxExportResult preview = await ReadAndPlanExportAsync(
                session, input, requirements, cancellationToken);
            if (!preview.CanPublish)
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            AutoResponderFarxSummary previewSummary =
                AutoResponderFarxOperation.Summary(preview.Entries, indeterminate: false, published: false);
            var descriptor = new AgentOperationDescriptor(
                "autoresponder.export_farx",
                requirements,
                AgentOperationEffects.StateChange | AgentOperationEffects.SensitiveDataExport,
                hash,
                Localization.GetLocalizedString(
                    "AGENT_AUTORESPONDER_FARX_EXPORT_APPROVAL",
                    input.Id,
                    UntrustedText.Show(input.FileName, 260),
                    input.Length,
                    input.Sha256,
                    folder.Path,
                    UntrustedText.Show(fileName, 260),
                    previewSummary.EntryCount,
                    previewSummary.Converted,
                    previewSummary.Approximated,
                    previewSummary.Unsupported),
                confirmationRequired: true,
                rawLocalOutput: true);
            cancellationToken.ThrowIfCancellationRequested();
            return Runtime.Submit(session, descriptor, idempotencyKey, async context =>
            {
                DemandAccepting();
                Runtime.Demand(session, requirements);
                AgentLimits limits = Runtime.GetResponseLimits(session);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
                try
                {
                    AutoResponderFarxExportResult current = await ReadAndPlanExportAsync(
                        session, input, requirements, deadline.Token);
                    if (!current.CanPublish || current.Content == null)
                        throw new AgentAccessException(AgentAccessError.SourceChanged);
                    using var content = new MemoryStream(current.Content, writable: false);
                    long length = await FileExports.SaveAutoResponderFarxAsync(
                        content, destination, AutoResponderFarxReader.MaximumFileBytes,
                        async token =>
                        {
                            token.ThrowIfCancellationRequested();
                            DemandAccepting();
                            Runtime.Demand(session, requirements);
                            await Inputs.ValidateAsync(input.Id, AutoResponderFarxReader.MaximumFileBytes, token);
                        }, deadline.Token);
                    AutoResponderFarxSummary summary =
                        AutoResponderFarxOperation.Summary(current.Entries, indeterminate: false, published: true);
                    return AgentJson.Encode(new
                    {
                        inputId,
                        inputLength,
                        inputSha256,
                        folderId,
                        fileName,
                        length,
                        published = true,
                        summary.EntryCount,
                        summary.Converted,
                        summary.Approximated,
                        summary.Unsupported,
                        summary.Reasons,
                    });
                }
                catch (CaptureFileException exception)
                {
                    throw AgentFileErrors.Translate(exception);
                }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                {
                    throw new AgentAccessException(AgentAccessError.QueryTimeout);
                }
            }, async token =>
            {
                try
                {
                    DemandExactInput(ExactInput(
                        input.Id, input.Length, input.Sha256, CaptureInputKind.AutoResponderRules), input);
                    await Inputs.ValidateAsync(input.Id, AutoResponderFarxReader.MaximumFileBytes, token);
                    await FileExports.ValidateAutoResponderFarxAsync(destination, token);
                    return true;
                }
                catch (Exception exception) when (exception is CaptureFileException or AgentAccessException)
                {
                    return false;
                }
            });
        }

        internal async Task<Guid> ExportAutoResponderFarxPathAsync(
            AgentSession session,
            string inputPath,
            string outputPath,
            string idempotencyKey,
            CancellationToken cancellationToken)
        {
            DemandAccepting();
            Runtime.Demand(session);
            string hash = AgentOperationDescriptor.Hash(new { inputPath, outputPath });
            Guid? replay = Runtime.FindReplay(session, idempotencyKey, "autoresponder.export_farx", hash);
            if (replay.HasValue) return replay.Value;
            InputFileDescriptor input = await AgentLocalFileRequests.InputAsync(
                Runtime, session, Inputs, inputPath, CaptureInputKind.AutoResponderRules,
                AutoResponderFarxReader.MaximumFileBytes, cancellationToken);
            CaptureLocalDestination output = await AgentLocalFileRequests.OutputAsync(
                Runtime, session, FileExports, outputPath, ".farx", overwrite: false,
                cancellationToken: cancellationToken);
            return await ExportAutoResponderFarxAsync(
                session, input.Id, input.Length, input.Sha256, output.FolderId, output.FileName,
                idempotencyKey, cancellationToken, hash);
        }

        private async Task<AutoResponderFarxExportResult> ReadAndPlanExportAsync(
            AgentSession session,
            InputFileDescriptor input,
            AgentPermission[] requirements,
            CancellationToken cancellationToken)
        {
            try
            {
                return await Inputs.ReadAutoResponderRuleFileAsync(
                    input.Id, CaptureInputKind.AutoResponderRules, AutoResponderFarxReader.MaximumFileBytes,
                    (admitted, stream, token) =>
                    {
                        DemandExactInput(admitted, input);
                        Runtime.Demand(session, requirements);
                        OperationResult<AutoResponderRuleSet> loaded = AutoResponderRuleFileReader.Read(stream, token);
                        if (!loaded.Succeeded)
                            throw new AgentAccessException(AgentAccessError.InvalidRequest);
                        return Task.FromResult(AutoResponderFarxOperation.Export(loaded.Value, token));
                    }, cancellationToken);
            }
            catch (CaptureFileException exception)
            {
                throw AgentFileErrors.Translate(exception);
            }
            catch (IOException)
            {
                throw new AgentAccessException(AgentAccessError.ExecutionFailed);
            }
        }

        private async Task ValidateFarxDestinationAsync(
            CaptureLocalDestination destination, CancellationToken cancellationToken)
        {
            try
            {
                await FileExports.ValidateAutoResponderFarxAsync(destination, cancellationToken);
            }
            catch (CaptureFileException exception)
            {
                throw AgentFileErrors.Translate(exception);
            }
        }

        private InputFileDescriptor ExactInput(
            Guid inputId, long length, string sha256, CaptureInputKind kind)
        {
            if (inputId == Guid.Empty || length < 0 || sha256?.Length != 64 ||
                !sha256.All(Uri.IsHexDigit))
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            if (Inputs == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            InputFileDescriptor input = Inputs.GetInputs().SingleOrDefault(item => item.Id == inputId)
                ?? throw new AgentAccessException(AgentAccessError.OperationNotFound);
            if (input.Kind != kind || input.Length != length ||
                !input.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            return input;
        }

        private static void DemandExactInput(InputFileDescriptor actual, InputFileDescriptor expected)
        {
            if (actual.Id != expected.Id || actual.Kind != expected.Kind || actual.Length != expected.Length ||
                !actual.Sha256.Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new AgentAccessException(AgentAccessError.SourceChanged);
        }
    }
}
