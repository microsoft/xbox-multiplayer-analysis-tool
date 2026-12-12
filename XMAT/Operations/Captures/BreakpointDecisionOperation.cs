// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.Operations.Captures
{
    // Generation prevents a stale decision from reaching a later run.
    internal sealed record BreakpointDecisionRequest(BreakpointOperator Target, long Generation, Guid PauseId, bool Resume);

    internal sealed class BreakpointDecisionOperation : IOperation<BreakpointDecisionRequest, BreakpointDecisionStatus>
    {
        internal const string NotPendingCode = "capture.breakpoint.not-pending";
        internal const string RunEndedCode = "capture.breakpoint.run-ended";
        internal const string CancelledCode = "capture.breakpoint.cancelled";

        public Task<OperationResult<BreakpointDecisionStatus>> ExecuteAsync(
            BreakpointDecisionRequest request, OperationContext context, CancellationToken cancellationToken) =>
            Task.FromResult(Decide(request, cancellationToken));

        internal static OperationResult<BreakpointDecisionStatus> Decide(
            BreakpointDecisionRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (cancellationToken.IsCancellationRequested)
                return Refused(OperationOutcome.Cancelled, BreakpointDecisionStatus.NotMade, CancelledCode,
                    "The decision was cancelled before it was made.");
            BreakpointDecisionStatus status = request.Target?.TryDecide(request.Generation, request.PauseId, request.Resume) ??
                BreakpointDecisionStatus.RunEnded;
            return status switch
            {
                BreakpointDecisionStatus.Accepted => OperationResult<BreakpointDecisionStatus>.Success(status),
                BreakpointDecisionStatus.NotPending => Refused(OperationOutcome.Conflict, status, NotPendingCode,
                    "The request is no longer paused."),
                _ => Refused(OperationOutcome.PrerequisiteMissing, status, RunEndedCode,
                    "The capture that paused the request is no longer running."),
            };
        }

        private static OperationResult<BreakpointDecisionStatus> Refused(
            OperationOutcome outcome, BreakpointDecisionStatus status, string code, string message) =>
            new(outcome, status, [new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message)]);
    }
}
