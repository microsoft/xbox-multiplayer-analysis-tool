// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Storage;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Operations.AutoResponder
{
    internal sealed record AutoResponderSazImportRequest(string Input, string Output, bool IncludeSensitive);

    // Neither preview nor publication has access to a live ruleset. Publication requires a separate content opt-in.
    internal sealed class AutoResponderSazImportOperation : IOperation<AutoResponderSazImportRequest, int>
    {
        public Task<OperationResult<int>> ExecuteAsync(
            AutoResponderSazImportRequest request, OperationContext context, CancellationToken cancellationToken) =>
            Task.Run(() => Import(request, cancellationToken), CancellationToken.None);

        private static OperationResult<int> Import(AutoResponderSazImportRequest request, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (request == null || string.IsNullOrWhiteSpace(request.Input) ||
                    (request.Output != null) != request.IncludeSensitive)
                    return Invalid();

                BoundedSazReadResult frames = AutoResponderLocalInput.ReadArchive(request.Input, token);

                // Every session of the archive becomes a rule, or the archive is refused.
                var converted = AutoResponderSessionRulesOperation.CreateDrafts(new(frames.Records), token);
                if (converted.Outcome == OperationOutcome.Cancelled) return Cancelled();
                if (!converted.Succeeded) return Invalid();
                var drafts = new AutoResponderRules();
                drafts.AddRange(converted.Value.Drafts);
                string json = drafts.Export();
                token.ThrowIfCancellationRequested();
                if (request.Output != null)
                {
                    var publication = PrivateFilePublisher.Publish(request.Output,
                        output => output.Write(Encoding.UTF8.GetBytes(json)), token);
                    switch (publication)
                    {
                        case PrivateFilePublication.Published: break;
                        case PrivateFilePublication.Cancelled: return Cancelled();
                        case PrivateFilePublication.Exists:
                            return Failure(OperationOutcome.Conflict, "autoresponder.output.exists", "The output already exists.");
                        case PrivateFilePublication.CleanupFailed:
                            return Failure(OperationOutcome.CleanupFailed, "autoresponder.output.cleanup", "Private output cleanup failed.");
                        default:
                            return Failure(OperationOutcome.Failed, "autoresponder.output.failed", "The private rule file could not be published.");
                    }
                }
                return OperationResult<int>.Success(frames.Records.Count);
            }
            catch (OperationCanceledException) { return Cancelled(); }
            catch (Exception ex) when (ex is BoundedSazException or InvalidDataException or ArgumentException or IOException or
                UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) { return Invalid(); }
        }

        private static OperationResult<int> Invalid() => Failure(OperationOutcome.InvalidInput, "autoresponder.import.invalid",
            "The local archive could not be converted in full. Check its format, response completeness and size limits.");
        private static OperationResult<int> Cancelled() => Failure(OperationOutcome.Cancelled, "autoresponder.cancelled",
            "AutoResponder import was cancelled.");
        private static OperationResult<int> Failure(OperationOutcome outcome, string code, string message) =>
            OperationResult<int>.Failure(outcome, new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}
